using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Tools;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class WorkstreamBRemediationTests : IDisposable
{
    private readonly string _rootDir;
    private readonly string _workspaceDir;

    public WorkstreamBRemediationTests()
    {
        _rootDir = Path.Combine(Path.GetTempPath(), $"le-ws-b-{Guid.NewGuid():N}");
        _workspaceDir = Path.Combine(_rootDir, "workspace");
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_rootDir))
            {
                Directory.Delete(_rootDir, recursive: true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private static Dat64TablePatcher CreateEmptyPatcher(Dat64TableSchema schema)
    {
        byte[] sentinel = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        return new Dat64TablePatcher(emptyTable);
    }

    private static byte[] BuildSyntheticBaseItemTypesDat(int rowCount)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["BaseItemTypes"];
        Assert.True(schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol));
        Assert.True(schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol));
        Assert.True(schema.TryResolveColumn("Width", out Dat64ColumnSchema? widthCol));
        Assert.True(schema.TryResolveColumn("Height", out Dat64ColumnSchema? heightCol));
        Assert.True(schema.TryResolveColumn("DropLevel", out Dat64ColumnSchema? dropCol));

        Dat64TablePatcher patcher = CreateEmptyPatcher(schema);
        for (int i = 0; i < rowCount; i++)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol!.Offset, $"Metadata/Items/Weapons/TestBlade{i}");
            patcher.SetStringFresh(row, nameCol!.Offset, i % 2 == 0 ? $"Iron Blade {i}" : $"Steel Axe {i}");
            Dat64TablePatcher.WriteInt32(row, widthCol!.Offset, 1);
            Dat64TablePatcher.WriteInt32(row, heightCol!.Offset, 3);
            Dat64TablePatcher.WriteInt32(row, dropCol!.Offset, 1 + i);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildSyntheticStatsDat()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Stats"];
        Assert.True(schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol));
        schema.TryResolveColumn("Text", out Dat64ColumnSchema? textCol);

        Dat64TablePatcher patcher = CreateEmptyPatcher(schema);
        string[] ids = ["base_maximum_life", "local_physical_damage_+%", "base_fire_damage_resistance_%"];
        for (int i = 0; i < ids.Length; i++)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol!.Offset, ids[i]);
            if (textCol is not null)
            {
                patcher.SetStringFresh(row, textCol.Offset, ids[i].Replace('_', ' '));
            }

            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildSyntheticModsDat()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Mods"];
        Assert.True(schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol));
        Assert.True(schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol));
        Assert.True(schema.TryResolveColumn("Level", out Dat64ColumnSchema? lvlCol));
        Assert.True(schema.TryResolveColumn("StatsKey1", out Dat64ColumnSchema? sk1));
        Assert.True(schema.TryResolveColumn("Stat1Min", out Dat64ColumnSchema? s1Min));
        Assert.True(schema.TryResolveColumn("Stat1Max", out Dat64ColumnSchema? s1Max));

        Dat64TablePatcher patcher = CreateEmptyPatcher(schema);
        byte[] row = patcher.CreateBlankRow(schema);
        patcher.SetStringFresh(row, idCol!.Offset, "IncreasedLife1");
        patcher.SetStringFresh(row, nameCol!.Offset, "Hale");
        Dat64TablePatcher.WriteInt32(row, lvlCol!.Offset, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(sk1!.Offset, 8), 0UL);
        Dat64TablePatcher.WriteInt32(row, s1Min!.Offset, 10);
        Dat64TablePatcher.WriteInt32(row, s1Max!.Offset, 19);
        patcher.AppendRow(row);
        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildSyntheticPassiveSkillsDat()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        Assert.True(schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol));
        Assert.True(schema.TryResolveColumn("Name", out Dat64ColumnSchema? nameCol));
        Assert.True(schema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? graphIdCol));
        Assert.True(schema.TryResolveColumn("Stats", out Dat64ColumnSchema? statsCol));

        Dat64TablePatcher patcher = CreateEmptyPatcher(schema);
        byte[] row = patcher.CreateBlankRow(schema);
        patcher.SetStringFresh(row, idCol!.Offset, "test_node_1");
        patcher.SetStringFresh(row, nameCol!.Offset, "Test Node");
        Dat64TablePatcher.WriteUInt16(row, graphIdCol!.Offset, 100);
        patcher.SetForeignRowArray(row, statsCol!.Offset, [0UL, 1UL]);
        patcher.AppendRow(row);
        return patcher.BuildAndVerify().Serialize();
    }

    [Fact]
    public void DataTableService_FilteredPagination_Insert_Delete_ArrayEdit_AndSchemaDir()
    {
        var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = BuildSyntheticBaseItemTypesDat(12),
            ["data/passiveskills.datc64"] = BuildSyntheticPassiveSkillsDat(),
        };

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);

        // 1. Filtered pagination + column projection
        DatInspectResult page1 = assets.Data.InspectDat(
            "data/baseitemtypes.datc64",
            offset: 0,
            limit: 3,
            filter: "Iron Blade",
            filterColumn: "Name",
            columns: ["Id", "Name", "DropLevel"]);
        Assert.True(page1.SchemaMatched);
        Assert.Equal(3, page1.Rows.Count);
        Assert.Equal(6, page1.MatchedCount);
        Assert.True(page1.HasMore);
        Assert.NotNull(page1.NextOffset);
        Assert.Equal(3, page1.Columns.Count);

        DatInspectResult page2 = assets.Data.InspectDat(
            "data/baseitemtypes.datc64",
            offset: page1.NextOffset!.Value,
            limit: 3,
            filter: "Iron Blade",
            filterColumn: "Name");
        Assert.Equal(3, page2.Rows.Count);
        Assert.False(page2.HasMore);

        // 2. InsertDatRow (clone + override)
        var insertRes = assets.Data.InsertDatRow(
            "data/baseitemtypes.datc64",
            templateRowIndex: 0,
            initialValues: new Dictionary<string, string?> { ["Name"] = "Cloned Void Blade", ["DropLevel"] = "77" });
        Assert.True(insertRes.Ok);
        Assert.Equal(12, insertRes.Data!.InsertedRowIndex);
        Assert.Equal(13, insertRes.Data.NewRowCount);

        DatInspectResult afterInsert = assets.Data.InspectDat("data/baseitemtypes.datc64", offset: 12, limit: 1);
        Assert.Single(afterInsert.Rows);
        Assert.Equal("Cloned Void Blade", afterInsert.Rows[0]["Name"]?.ToString());

        // 3. DeleteDatRow + Undo restores row count
        var deleteRes = assets.Data.DeleteDatRow("data/baseitemtypes.datc64", rowIndex: 12);
        Assert.True(deleteRes.Ok);
        Assert.Equal(12, deleteRes.Data!.NewRowCount);

        var undoRes = assets.Undo();
        Assert.True(undoRes.Ok);
        DatInspectResult afterUndo = assets.Data.InspectDat("data/baseitemtypes.datc64", offset: 0, limit: 50);
        Assert.Equal(13, afterUndo.RowCount);

        // 4. EditDatArrayCell on PassiveSkills.Stats
        var arrayRes = assets.Data.EditDatArrayCell("data/passiveskills.datc64", rowIndex: 0, columnName: "Stats", values: ["2", "0"]);
        Assert.True(arrayRes.Ok);
        Assert.Equal(["2", "0"], arrayRes.Data!.AfterValues);

        // 5. External schemaDir override falls back gracefully when empty
        string customSchemaDir = Path.Combine(_rootDir, "custom-schemas");
        Directory.CreateDirectory(customSchemaDir);
        DatInspectResult customSchemaRes = assets.Data.InspectDat("data/baseitemtypes.datc64", limit: 2, schemaDir: customSchemaDir);
        Assert.Equal(2, customSchemaRes.Rows.Count);
    }

    [Fact]
    public void DataTableEditorViewModel_OpensPaginatesFiltersInlineEditsInsertsDeletesDatc64()
    {
        var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = BuildSyntheticBaseItemTypesDat(8),
        };

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new DataTableEditorViewModel(assets, () => { });

        vm.RefreshDatabases();
        Assert.Contains("data/baseitemtypes.datc64", vm.Databases);

        vm.DatPageSize = 3;
        vm.SelectedDatabase = "data/baseitemtypes.datc64";
        Assert.True(vm.IsDatMode);
        Assert.False(vm.IsSqliteMode);
        Assert.Equal(3, vm.FilteredRows.Count);
        Assert.True(vm.DatHasMore);

        // Paginate forward and back
        vm.NextDatPageCommand.Execute(null);
        Assert.Equal(3, vm.FilteredRows.Count);
        Assert.Contains("offset 3", vm.DatPageSummary);
        vm.PreviousDatPageCommand.Execute(null);
        Assert.Contains("offset 0", vm.DatPageSummary);

        // Inline edit a cell
        vm.SelectedRow = vm.FilteredRows[0];
        DataTableRowField nameField = vm.SelectedRowFields.Single(f => f.Column == "Name");
        nameField.Value = "Reforged Blade";
        Assert.True(vm.HasModifiedRowFields);
        vm.ApplyRowChangesCommand.Execute(null);
        Assert.Contains("Updated 1 DAT64", vm.StatusMessage);

        // Insert & Delete row via commands
        vm.InsertDatRowCommand.Execute(null);
        Assert.Contains("Inserted row #", vm.StatusMessage);
        vm.SelectedRow = vm.FilteredRows[0];
        vm.DeleteDatRowCommand.Execute(null);
        Assert.Contains("Deleted row #", vm.StatusMessage);
    }

    [Fact]
    public void ItemCardEditorViewModel_PaginatesAndEditsModsStatSlots()
    {
        var archive = new InMemoryArchive
        {
            ["data/baseitemtypes.datc64"] = BuildSyntheticBaseItemTypesDat(10),
            ["data/stats.datc64"] = BuildSyntheticStatsDat(),
            ["data/mods.datc64"] = BuildSyntheticModsDat(),
        };

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new ItemCardEditorViewModel(assets, () => { });

        // Paginated browsing beyond hardcoded limit
        vm.PageSize = 4;
        vm.ActiveCategory = "BaseItemTypes";
        Assert.Equal(4, vm.Entities.Count);
        Assert.True(vm.HasMorePages);
        Assert.Equal(10, vm.TotalMatchedCount);

        vm.NextPageCommand.Execute(null);
        Assert.Equal(4, vm.Entities.Count);
        Assert.Equal(4, vm.CurrentPageOffset);

        // Mods.datc64 stat-slot editing
        vm.ActiveCategory = "Mods";
        Assert.True(vm.SupportsStatListEditing);
        Assert.Single(vm.Entities);
        vm.SelectedEntity = vm.Entities[0];
        Assert.Single(vm.EditableStats);
        Assert.True(vm.EditableStats[0].HasRange);
        Assert.Equal("10", vm.EditableStats[0].ValueText);
        Assert.Equal("19", vm.EditableStats[0].MaxValueText);

        vm.EditableStats[0].ValueText = "25";
        vm.EditableStats[0].MaxValueText = "40";
        vm.SaveCommand.Execute(null);

        ModEffectInfo? updated = assets.Data.GetModEffect(0);
        Assert.NotNull(updated);
        Assert.Single(updated!.Stats);
        Assert.Equal(25, updated.Stats[0].MinValue);
        Assert.Equal(40, updated.Stats[0].MaxValue);
    }

    [Fact]
    public void StructuredAssetInspector_ExpandedActions_DryRun_Terrain_AndGeal()
    {
        string otContent = "version 2\nextends \"Metadata/Items/Item\"\n\nBase\n{\n\ttag = \"old_tag\"\n}\n";
        string uiContent = "const WIDTH = 200;\nbegin Panel\n\tid = \"root\";\n\twidth = 200;\nend\n";
        string armContent = "version 28\n1\n\"tile_a\"\nk 2 2 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\nn s\no f 0\n";
        string gealContent = "version 1\non_create\n{\n\tset_var(\"x\", 1)\n}\n";

        var archive = new InMemoryArchive
        {
            ["metadata/items/test.ot"] = Encoding.Unicode.GetBytes(otContent),
            ["metadata/ui/test.ui"] = Encoding.UTF8.GetBytes(uiContent),
            ["metadata/terrain/test.arm"] = Encoding.Unicode.GetBytes(armContent),
            ["metadata/scripts/test.geal"] = Encoding.UTF8.GetBytes(gealContent),
        };

        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var inspector = new StructuredAssetInspectorViewModel(assets, () => { });

        // 1. Dry-run preview does not mutate workspace
        inspector.LoadAssetByPath("metadata/items/test.ot");
        inspector.SelectedAction = "add_section";
        inspector.TargetScopeInput = "Weapon";
        inspector.PreviewStructuredEditCommand.Execute(null);
        Assert.True(inspector.HasDryRunDiffPreview);
        Assert.Contains("Weapon", inspector.DryRunDiffPreview);
        Assert.False(ws.WorkspaceFileExists("metadata/items/test.ot"));

        // 2. Apply add_section + remove_key
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.True(ws.WorkspaceFileExists("metadata/items/test.ot"));

        inspector.SelectedAction = "remove_key";
        inspector.TargetScopeInput = "Base";
        inspector.EditKeyInput = "tag";
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.DoesNotContain("old_tag", assets.ReadAsset("metadata/items/test.ot").Text ?? string.Empty);

        // 3. UI set_const
        inspector.LoadAssetByPath("metadata/ui/test.ui");
        inspector.SelectedAction = "set_const";
        inspector.EditKeyInput = "WIDTH";
        inspector.EditValueInput = "320";
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("320", assets.ReadAsset("metadata/ui/test.ui").Text ?? string.Empty);

        // 4. ARM set_cell
        inspector.LoadAssetByPath("metadata/terrain/test.arm");
        inspector.SelectedAction = "set_cell";
        inspector.EditKeyInput = "0,0";
        inspector.EditValueInput = "s";
        inspector.ApplyStructuredEditCommand.Execute(null);
        Assert.Contains("set_cell", inspector.StatusMessage);

        // 5. GEAL validation
        inspector.LoadAssetByPath("metadata/scripts/test.geal");
        inspector.ValidateGealCommand.Execute(null);
        Assert.Contains("GEAL", inspector.StatusMessage);
    }

    [Fact]
    public async Task WorkspaceSearch_ColorizedDiff_ConflictResolution_AndPersistentHistory()
    {
        var archive = new InMemoryArchive
        {
            ["metadata/items/sword.ot"] = Encoding.Unicode.GetBytes("version 2\nBase\n{\n\tname = \"Stock Sword\"\n}\n"),
        };

        using (var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true))
        using (var assets = new AssetService(ws))
        {
            // Modify file in workspace so we get a transaction + conflict/diff
            var patchRes = assets.PatchAsset("metadata/items/sword.ot", new AssetPatchRequest(Find: "Stock Sword", Replace: "Modded Aether Sword"));
            Assert.True(patchRes.Ok);

            // WorkspaceSearchService: UTF-16LE + regex
            WorkspaceSearchReport searchRes = assets.Search.Search(@"Modded\s+Aether", useRegex: true, caseSensitive: true);
            Assert.Single(searchRes.Hits);
            Assert.Equal("metadata/items/sword.ot", searchRes.Hits[0].VirtualPath);
            Assert.Equal("Modded Aether", searchRes.Hits[0].MatchText);

            // Colorized diff lines
            IReadOnlyList<DiffLineItem> diffLines = SemanticDiffEngine.ParseUnifiedDiffLines(
                "--- a/metadata/items/sword.ot\n+++ b/metadata/items/sword.ot\n@@ -1,3 +1,3 @@\n version 2\n-\tname = \"Stock Sword\"\n+\tname = \"Modded Aether Sword\"\n");
            Assert.Contains(diffLines, l => l.IsHeader);
            Assert.Contains(diffLines, l => l.IsHunk);
            Assert.Contains(diffLines, l => l.IsRemoved);
            Assert.Contains(diffLines, l => l.IsAdded);
            Assert.Contains(diffLines, l => l.IsContext);

            // ModPackagerViewModel: search + conflict Keep Mine / Keep Theirs
            using var packager = new ModPackagerViewModel(assets, _ => { });
            packager.WorkspaceSearchQuery = "Aether";
            WorkspaceSearchReport uiSearch = await packager.RunWorkspaceSearchAsync();
            Assert.Single(uiSearch.Hits);
            Assert.Single(packager.WorkspaceSearchHits);

            packager.RunConflictCheckCommand.Execute(null);
            Assert.NotEmpty(packager.ConflictItems);
            packager.SelectedConflictItem = packager.ConflictItems[0];
            Assert.NotEmpty(packager.SelectedConflictDiffLines);
            packager.ConflictItems[0].KeepTheirsCommand.Execute(null);
            Assert.Equal("Kept Theirs", packager.ConflictItems[0].ResolutionStatus);
            Assert.Contains("Stock Sword", assets.ReadAsset("metadata/items/sword.ot").Text ?? string.Empty);
        }

        // Re-open fresh AssetService on same workspace -> persisted transaction history survives restart!
        using (var ws2 = new EditorWorkspace(_workspaceDir, archive, allowWrites: true))
        using (var assets2 = new AssetService(ws2))
        {
            IReadOnlyList<TransactionSummary> history = assets2.TransactionLog.GetHistory();
            Assert.NotEmpty(history);
            Assert.Contains(history, t => t.Description == "asset_patch");
        }
    }

    [Fact]
    public void AssetScaffoldService_AllSixTemplates_DryRunAndCommit()
    {
        using var ws = new EditorWorkspace(_workspaceDir, new InMemoryArchive(), allowWrites: true);
        using var assets = new AssetService(ws);

        IReadOnlyList<AssetScaffoldTemplateInfo> templates = assets.Scaffolds.ListTemplates();
        Assert.Equal(6, templates.Count);

        foreach (AssetScaffoldTemplateInfo tpl in templates)
        {
            var req = new AssetScaffoldRequest(tpl.Kind, $"test_{tpl.Kind}", $"Test {tpl.DisplayName}", "Generated test asset");
            var dry = assets.Scaffolds.CreateScaffold(req, dryRun: true);
            Assert.True(dry.Ok);
            Assert.NotEmpty(dry.Data!.Files);

            var applied = assets.Scaffolds.CreateScaffold(req, dryRun: false);
            Assert.True(applied.Ok);
            foreach (ScaffoldedFilePreview file in applied.Data!.Files)
            {
                Assert.True(ws.WorkspaceFileExists(file.VirtualPath), $"Expected scaffolded file '{file.VirtualPath}' to exist.");
            }
        }
    }

    [Fact]
    public async Task P2Formats_Pet_Wwise_Hlsl_ArmGrid_DdsPng_AndExternalToolRunner()
    {
        // 1. .pet particle codec & validator
        string petText = "version 1\nEmitter\n{\n    rate = 25.5\n    lifetime = 1.2\n}\n";
        PetDocument petDoc = PetParticleCodec.ParseText(petText, "metadata/particles/fire.pet");
        Assert.Equal(1, petDoc.Version);
        Assert.Single(petDoc.Sections);
        Assert.Empty(PetParticleCodec.ValidateText(petText, "metadata/particles/fire.pet"));
        Assert.NotEmpty(PetParticleCodec.ValidateText("Emitter {\n rate = not_a_number\n", "metadata/particles/bad.pet"));

        // 2. Wwise .bnk & .wem header inspector
        byte[] bnk = new byte[8 + 8 + 8 + 12 + 8 + 4];
        Encoding.ASCII.GetBytes("BKHD").CopyTo(bnk, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(4, 4), 8);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(8, 4), 140);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(12, 4), 0x12345678);
        Encoding.ASCII.GetBytes("DIDX").CopyTo(bnk, 16);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(20, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(24, 4), 999);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(28, 4), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(32, 4), 4096);
        Encoding.ASCII.GetBytes("HIRC").CopyTo(bnk, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(40, 4), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(bnk.AsSpan(44, 4), 7);

        WwiseBankInfo bankInfo = WwiseAudioInspector.InspectBank(bnk);
        Assert.True(bankInfo.IsValid);
        Assert.Equal(140u, bankInfo.BankVersion);
        Assert.Equal(0x12345678u, bankInfo.SoundBankId);
        Assert.Single(bankInfo.MediaEntries);
        Assert.Equal(7u, bankInfo.HircObjectCount);

        byte[] wem = new byte[44];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(wem, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(wem.AsSpan(4, 4), 36);
        Encoding.ASCII.GetBytes("WAVE").CopyTo(wem, 8);
        Encoding.ASCII.GetBytes("fmt ").CopyTo(wem, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(wem.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wem.AsSpan(20, 2), 0xFFFF); // Wwise Vorbis
        BinaryPrimitives.WriteUInt16LittleEndian(wem.AsSpan(22, 2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(wem.AsSpan(24, 4), 48000);
        BinaryPrimitives.WriteUInt32LittleEndian(wem.AsSpan(28, 4), 24000);
        Encoding.ASCII.GetBytes("data").CopyTo(wem, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(wem.AsSpan(40, 4), 48000);

        WwiseWemInfo wemInfo = WwiseAudioInspector.InspectWem(wem);
        Assert.True(wemInfo.IsValid);
        Assert.Equal("Wwise Vorbis", wemInfo.CodecName);
        Assert.Equal(48000u, wemInfo.SampleRate);
        Assert.Equal(2.0, wemInfo.EstimatedDurationSeconds, precision: 2);

        // 3. HLSL syntax validation
        string validHlsl = "cbuffer PerFrame { float4 tint; };\nfloat4 PSMain(float2 uv : TEXCOORD0) : SV_Target { return tint; }\n";
        HlslValidationResult hlslOk = HlslValidationService.Validate(validHlsl, "shaders/test.hlsl");
        Assert.True(hlslOk.Valid);
        Assert.Contains(hlslOk.Symbols, s => s.Name == "PerFrame");
        Assert.Contains(hlslOk.Symbols, s => s.Name == "PSMain");

        HlslValidationResult hlslBad = HlslValidationService.Validate("#endif\nfloat4 PSMain() { return 0;\n", "shaders/bad.hlsl");
        Assert.False(hlslBad.Valid);
        Assert.True(hlslBad.Diagnostics.Count >= 2);

        // 4. .arm 2D grid preview
        byte[] armBytes = Encoding.Unicode.GetBytes("version 28\n1\n\"wall_a\"\nk 2 2 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\nn s\no f 0\n");
        ArmGridPreviewModel grid = ArmGridPreviewService.BuildPreview(armBytes, "metadata/terrain/room.arm");
        Assert.Equal(2, grid.Width);
        Assert.Equal(2, grid.Height);
        Assert.Equal(4, grid.Cells.Count);
        Assert.Equal(".S\nO0", grid.AsciiPreview);

        // 5. .dds mipmap inspection, channel isolation & PNG export
        byte[] dds = new byte[128 + 16]; // 2x2 uncompressed 32-bit RGBA
        Encoding.ASCII.GetBytes("DDS ").CopyTo(dds, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(4, 4), 124);
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(12, 4), 2); // height
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(16, 4), 2); // width
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(28, 4), 1); // mipCount
        BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(88, 4), 32); // RGBBitCount
        dds[128] = 255; dds[129] = 128; dds[130] = 64; dds[131] = 200;

        DdsDetailedInfo ddsInfo = DdsInspectionService.Inspect(dds);
        Assert.True(ddsInfo.Header.IsValid);
        Assert.True(ddsInfo.HasAlphaChannel);
        Assert.Single(ddsInfo.MipLevels);
        Assert.Equal(16, ddsInfo.MipLevels[0].ByteSize);

        byte[]? pngBytes = DdsInspectionService.TryExportUncompressedDdsToPng(dds, DdsChannelMode.R);
        Assert.NotNull(pngBytes);
        Assert.True(pngBytes!.Length > 32);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], pngBytes[..4]);

        // 6. ExternalToolRunner wiring all 4 ExternalToolRegistry builders
        var recordedCalls = new List<(string Exe, IReadOnlyList<string> Args)>();
        var fakeExec = new RecordingExternalProcessExecutor(recordedCalls);
        string fakeBinDir = Path.Combine(_rootDir, "fake-tools");
        Directory.CreateDirectory(fakeBinDir);
        string[] toolFiles = OperatingSystem.IsWindows()
            ? ["blender.exe", "vgmstream-cli.exe", "ffmpeg.exe", "ffprobe.exe"]
            : ["blender", "vgmstream-cli", "ffmpeg", "ffprobe"];
        foreach (string tf in toolFiles)
        {
            File.WriteAllText(Path.Combine(fakeBinDir, tf), string.Empty);
        }

        var registry = new ExternalToolRegistry([fakeBinDir]);
        var runner = new ExternalToolRunner(registry, fakeExec);

        var r1 = await runner.RunBlenderGlbAsync("model.glb", "script.py", background: true);
        var r2 = await runner.RunVgmstreamDecodeAsync("sound.bnk", "out.wav", subsongIndex: 2);
        var r3 = await runner.RunFfmpegTranscodeToOggAsync("in.wav", "out.ogg", quality: 6);
        var r4 = await runner.RunFfprobeInspectAsync("clip.ogg");

        Assert.True(r1.Success);
        Assert.True(r2.Success);
        Assert.True(r3.Success);
        Assert.True(r4.Success);
        Assert.Equal(4, recordedCalls.Count);
        Assert.Contains("--background", recordedCalls[0].Args);
        Assert.Contains("-s", recordedCalls[1].Args);
        Assert.Contains("libvorbis", recordedCalls[2].Args);
        Assert.Contains("json", recordedCalls[3].Args);

        // Missing tool returns graceful failure without throwing
        var emptyRunner = new ExternalToolRunner(new ExternalToolRegistry([Path.Combine(_rootDir, "nonexistent")]), fakeExec);
        var missingRes = await emptyRunner.RunFfprobeInspectAsync("clip.ogg");
        Assert.False(missingRes.Success);
        Assert.Contains("not found", missingRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // AssetService integration for .pet, .bnk, .wem, .hlsl, .dds
        var archive = new InMemoryArchive
        {
            ["metadata/particles/fire.pet"] = Encoding.UTF8.GetBytes(petText),
            ["audio/test.bnk"] = bnk,
            ["audio/test.wem"] = wem,
            ["shaders/test.hlsl"] = Encoding.UTF8.GetBytes(validHlsl),
            ["art/test.dds"] = dds,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        Assert.IsType<PetDocument>(assets.ReadAsset("metadata/particles/fire.pet").Parsed);
        Assert.True(assets.ValidateAsset("metadata/particles/fire.pet").Valid);
        Assert.IsType<WwiseBankInfo>(assets.ReadAsset("audio/test.bnk").Parsed);
        Assert.True(assets.ValidateAsset("audio/test.bnk").Valid);
        Assert.IsType<WwiseWemInfo>(assets.ReadAsset("audio/test.wem").Parsed);
        Assert.True(assets.ValidateAsset("audio/test.wem").Valid);
        Assert.IsType<HlslValidationResult>(assets.ReadAsset("shaders/test.hlsl").Parsed);
        Assert.True(assets.ValidateAsset("shaders/test.hlsl").Valid);
        Assert.IsType<DdsDetailedInfo>(assets.ReadAsset("art/test.dds").Parsed);
    }

    private sealed class RecordingExternalProcessExecutor(List<(string Exe, IReadOnlyList<string> Args)> calls) : IExternalProcessExecutor
    {
        public Task<(int ExitCode, string StdOut, string StdErr)> ExecuteAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            calls.Add((executablePath, arguments));
            return Task.FromResult((0, "ok", string.Empty));
        }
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
