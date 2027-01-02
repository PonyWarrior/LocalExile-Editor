using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave3RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave3RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave3-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    private sealed class FakeStockArchive(IReadOnlyDictionary<string, byte[]> files) : IGameArchiveReader
    {
        public int FileCount => files.Count;

        public bool FileExists(string virtualPath) => files.ContainsKey(virtualPath.Replace('\\', '/').ToLowerInvariant());

        public bool TryReadFile(string virtualPath, out byte[] data)
        {
            if (files.TryGetValue(virtualPath.Replace('\\', '/').ToLowerInvariant(), out byte[]? found))
            {
                data = found;
                return true;
            }

            data = [];
            return false;
        }

        public byte[] ReadFile(string virtualPath)
            => TryReadFile(virtualPath, out byte[] data) ? data : throw new FileNotFoundException(virtualPath);

        public IReadOnlyList<string> ListPaths(string? prefix = null)
            => files.Keys
                .Where(key => string.IsNullOrEmpty(prefix) || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();

        public void Dispose() { }
    }

    private static byte[] BuildTestDatTable(Dat64TableSchema schema, params Action<Dat64TablePatcher, byte[]>[] rowBuilders)
    {
        byte[] header = new byte[4 + (rowBuilders.Length * schema.RowStride) + 8];
        BitConverter.GetBytes(rowBuilders.Length).CopyTo(header, 0);
        header[^8] = 0xBB; header[^7] = 0xBB; header[^6] = 0xBB; header[^5] = 0xBB;
        header[^4] = 0xBB; header[^3] = 0xBB; header[^2] = 0xBB; header[^1] = 0xBB;

        Dat64Table parsed = Dat64Table.Parse(header, utf32Strings: false);
        var patcher = new Dat64TablePatcher(parsed);
        for (int i = 0; i < rowBuilders.Length; i++)
        {
            byte[] row = new byte[schema.RowStride];
            rowBuilders[i](patcher, row);
            patcher.UpdateRow(i, row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    // 1. P0: ModPackagerService declares non-namespaced overlay files in nativeClient.replaces
    [Fact]
    public void ModPackagerService_DeclaresNonNamespacedOverlaysInReplaces_AndSkipsModNamespaced()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-pkg");
        string outDir = Path.Combine(_tempRoot, "out-pkg");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);

        ws.WriteAtomic("metadata/statdescriptions/custom.txt", Encoding.UTF8.GetBytes("description\n"));
        ws.WriteAtomic("metadata/mods/my-mod/custom.txt", Encoding.UTF8.GetBytes("description\n"));

        ModPackageResult result = assets.ModPackager.PackageMod(new ModPackageRequest(
            Id: "my-mod",
            Name: "My Mod",
            Version: "1.0.0",
            Author: "Tester",
            Description: "Overlay test",
            MinClientVersion: "0.5.0",
            OutputDirectory: outDir,
            CreateZip: false,
            ConvertDatToPatchJson: false));

        Assert.True(result.Ok, result.Summary);
        Assert.NotNull(result.ModJson);

        using JsonDocument doc = JsonDocument.Parse(result.ModJson!);
        JsonElement nc = doc.RootElement.GetProperty("nativeClient");
        List<string> replaces = nc.GetProperty("replaces").EnumerateArray().Select(e => e.GetString()!).ToList();
        List<string> overlays = nc.GetProperty("overlays").EnumerateArray().Select(e => e.GetString()!).ToList();

        Assert.Contains("metadata/statdescriptions/custom.txt", overlays, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("metadata/statdescriptions/custom.txt", replaces, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("metadata/mods/my-mod/custom.txt", replaces, StringComparer.OrdinalIgnoreCase);
    }

    // 2. P0: StructuredAssetInspectorViewModel lists more than 200 structured assets
    [Fact]
    public void StructuredAssetInspector_ListsMoreThan200Assets_IncludesOt()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 250; i++)
        {
            files[$"art/aaa_{i:D3}.mat"] = Encoding.UTF8.GetBytes("{}");
        }
        files["metadata/zzz_hero.ot"] = Encoding.UTF8.GetBytes("version 2\nBase\n{\n\ttag = \"hero\"\n}\n");

        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-list"), new FakeStockArchive(files), allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new StructuredAssetInspectorViewModel(assets, () => { });

        Assert.Equal(251, vm.Assets.Count);
        Assert.Contains(vm.Assets, a => a.VirtualPath.Equals("metadata/zzz_hero.ot", StringComparison.OrdinalIgnoreCase));
    }

    // 3. P1 (M026): ObjFileService navigates dotted nested section paths
    [Fact]
    public void ObjFileService_DottedSectionPath_NavigatesNestedSection()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-obj-nested"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);

        string ot = """
            version 2
            client
            {
                Transitionable
                {
                    state = "idle"
                }
            }
            """;
        ws.WriteAtomic("metadata/test/nested.ot", Encoding.UTF8.GetBytes(ot));

        AssetOperationResult<ObjInspectResult> editRes = assets.Obj.Edit(
            "metadata/test/nested.ot",
            new ObjEditRequest("set_key", Section: "client.Transitionable", Key: "state", Value: "\"open\""));

        Assert.True(editRes.Ok, editRes.ErrorMessage);
        Assert.NotNull(editRes.Data);
        Assert.DoesNotContain(editRes.Data!.Entries, e => e.Kind == "section" && e.Name == "client.Transitionable");

        ObjEntryDto client = Assert.Single(editRes.Data.Entries, e => e.Kind == "section" && e.Name == "client");
        ObjEntryDto trans = Assert.Single(client.Entries!, e => e.Kind == "section" && e.Name == "Transitionable");
        ObjEntryDto kv = Assert.Single(trans.Entries!, e => e.Kind == "kv" && e.Key == "state");
        Assert.Equal("\"open\"", kv.Value);
    }

    // 4. P1 (M022, M027, M029): Inspector wires ResolveInheritance, GEAL snippet validator, and Scaffold
    [Fact]
    public void StructuredAssetInspector_ResolveInheritance_GealSnippet_AndScaffold_Work()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["metadata/base/parent.ot"] = Encoding.UTF8.GetBytes("version 2\nBase\n{\n\tparent_key = \"from_parent\"\n}\n"),
            ["metadata/base/child.ot"] = Encoding.UTF8.GetBytes("version 2\nextends \"metadata/base/parent.ot\"\nBase\n{\n\tchild_key = \"from_child\"\n}\n"),
        };

        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-wire"), new FakeStockArchive(files), allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new StructuredAssetInspectorViewModel(assets, () => { });

        // M022: ResolveInheritance toggle
        vm.LoadAssetByPath("metadata/base/child.ot");
        Assert.DoesNotContain(vm.FilteredFields, f => f.Path == "Base.parent_key");
        vm.ResolveInheritance = true;
        Assert.Contains(vm.FilteredFields, f => f.Path == "Base.parent_key");

        // M027: Standalone GEAL snippet validator
        vm.GealSnippetInput = "OnLoad();";
        vm.ValidateGealSnippet();
        Assert.StartsWith("VALID", vm.GealSnippetOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INVALID", vm.GealSnippetOutput, StringComparison.OrdinalIgnoreCase);

        vm.GealSnippetInput = "if (unclosed";
        vm.ValidateGealSnippet();
        Assert.StartsWith("INVALID", vm.GealSnippetOutput, StringComparison.OrdinalIgnoreCase);

        // M029: Scaffold from ViewModel
        vm.ScaffoldKind = AssetScaffoldKind.EntityOtAo;
        vm.ScaffoldId = "w3_test_mob";
        vm.ScaffoldDisplayName = "Wave 3 Mob";
        vm.RunScaffoldAsset();
        Assert.True(ws.WorkspaceFileExists("metadata/monsters/w3_test_mob.ot"));
        Assert.True(ws.WorkspaceFileExists("metadata/monsters/w3_test_mob.ao"));

        // Overwrite without force fails with Conflict
        AssetOperationResult<AssetScaffoldResult> dupRes = assets.Scaffolds.CreateScaffold(
            new AssetScaffoldRequest(AssetScaffoldKind.EntityOtAo, "w3_test_mob", "Wave 3 Mob"),
            dryRun: false,
            force: false);
        Assert.False(dupRes.Ok);
        Assert.Equal(EditorErrorCodes.Conflict, dupRes.ErrorCode);
    }

    // 5. P1 (M030): LoadAssetByPath refreshes same path after disk change / undo
    [Fact]
    public void StructuredAssetInspector_LoadAssetByPath_ForcesReloadOnSamePath()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-stale"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);

        ws.WriteAtomic("metadata/test/item.ot", Encoding.UTF8.GetBytes("version 2\nBase\n{\n\tval = \"before\"\n}\n"));
        var vm = new StructuredAssetInspectorViewModel(assets, () => { });
        vm.LoadAssetByPath("metadata/test/item.ot");
        Assert.Contains(vm.FilteredFields, f => f.Value == "\"before\"");

        ws.WriteAtomic("metadata/test/item.ot", Encoding.UTF8.GetBytes("version 2\nBase\n{\n\tval = \"after\"\n}\n"));
        vm.LoadAssetByPath("metadata/test/item.ot");
        Assert.Contains(vm.FilteredFields, f => f.Value == "\"after\"");
    }

    // 6. P2: LCS diff (1 inserted line = 1 change), no OBJ003 on extends "nothing", M023/M024/M025 errors
    [Fact]
    public void SemanticDiff_Lcs_OneInsertedLineProducesOneChange()
    {
        List<string> lines = Enumerable.Range(1, 72).Select(i => $"line_{i} = {i}").ToList();
        string before = string.Join("\n", lines);
        lines.Insert(10, "inserted_line = 999");
        string after = string.Join("\n", lines);

        SemanticDiff diff = SemanticDiffEngine.ComputeTextDiff("metadata/test.ot", before, after);
        Assert.Single(diff.Changes);
        Assert.Equal("added", diff.Changes[0].Kind);
        Assert.Equal("inserted_line = 999", diff.Changes[0].After);
    }

    [Fact]
    public void ObjFileService_NothingParentNoObj003_AndEdgeCaseErrors()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-obj-edge"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);

        ws.WriteAtomic("metadata/test/root.ot", Encoding.UTF8.GetBytes("version 2\nextends \"nothing\"\nBase\n{\n\talpha = \"1\"\n}\n"));

        ObjInspectResult inspected = assets.Obj.Inspect("metadata/test/root.ot", resolveInheritance: true);
        Assert.DoesNotContain(inspected.Diagnostics, d => d.Code == "OBJ003");

        // M023: remove_extends missing parent
        AssetOperationResult<ObjInspectResult> m023 = assets.Obj.Edit(
            "metadata/test/root.ot",
            new ObjEditRequest("remove_extends", ParentPath: "metadata/missing.ot"));
        Assert.False(m023.Ok);
        Assert.Equal(EditorErrorCodes.NotFound, m023.ErrorCode);

        // M024: add_section duplicate section
        AssetOperationResult<ObjInspectResult> m024 = assets.Obj.Edit(
            "metadata/test/root.ot",
            new ObjEditRequest("add_section", Section: "Base"));
        Assert.False(m024.Ok);
        Assert.Equal(EditorErrorCodes.Conflict, m024.ErrorCode);

        // M025: remove_key missing key
        AssetOperationResult<ObjInspectResult> m025 = assets.Obj.Edit(
            "metadata/test/root.ot",
            new ObjEditRequest("remove_key", Section: "Base", Key: "does_not_exist"));
        Assert.False(m025.Ok);
        Assert.Equal(EditorErrorCodes.NotFound, m025.ErrorCode);
    }

    // 7. P1 (BUG-W2R2-001): CLI accepts --force flag
    [Fact]
    public async Task Cli_AcceptsForceFlagWithoutUnknownOptionError()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-cli-force");
        Directory.CreateDirectory(wsDir);
        int exitCode = await LocalExile.Editor.Cli.Program.Main(["inspect", "missing.ot", "--workspace", wsDir, "--force"]);
        Assert.NotEqual(LocalExile.Editor.Cli.CliExitCodes.InvalidArgument, exitCode);
    }

    // 8. P1 (BUG-W2R2-002): ApplyDatRowChanges allows paired Stat1Min/Stat1Max shift in one atomic step
    [Fact]
    public void DataTableEditor_ApplyDatRowChanges_AllowsPairedStatRangeShift()
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Mods"];
        schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol);
        schema.TryResolveColumn("Stat1Min", out Dat64ColumnSchema? minCol);
        schema.TryResolveColumn("Stat1Max", out Dat64ColumnSchema? maxCol);
        Assert.NotNull(idCol);
        Assert.NotNull(minCol);
        Assert.NotNull(maxCol);

        byte[] datBytes = BuildTestDatTable(schema, (patcher, row) =>
        {
            patcher.SetStringFresh(row, idCol!.Offset, "TestMod1");
            BitConverter.GetBytes(10).CopyTo(row, minCol!.Offset);
            BitConverter.GetBytes(24).CopyTo(row, maxCol!.Offset);
        });

        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-dat-range"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        ws.WriteAtomic("data/mods.datc64", datBytes);
        using var assets = new AssetService(ws);
        var vm = new DataTableEditorViewModel(assets, () => { });

        vm.SelectedDatabase = "data/mods.datc64";
        Assert.NotNull(vm.SelectedRow);

        DataTableRowField minField = Assert.Single(vm.SelectedRowFields, f => f.Column == "Stat1Min");
        DataTableRowField maxField = Assert.Single(vm.SelectedRowFields, f => f.Column == "Stat1Max");
        minField.Value = "100";
        maxField.Value = "120";

        int beforeUndo = assets.Session.Transactions.UndoCount;
        vm.ApplyRowChangesCommand.Execute(null);
        Assert.Equal(beforeUndo + 1, assets.Session.Transactions.UndoCount);
        Assert.Equal("100", vm.SelectedRowFields.First(f => f.Column == "Stat1Min").Value);
        Assert.Equal("120", vm.SelectedRowFields.First(f => f.Column == "Stat1Max").Value);

        // Decreasing paired shift (100..120) -> (10..24) also succeeds in one atomic row undo step
        vm.SelectedRowFields.First(f => f.Column == "Stat1Min").Value = "10";
        vm.SelectedRowFields.First(f => f.Column == "Stat1Max").Value = "24";
        vm.ApplyRowChangesCommand.Execute(null);
        Assert.Equal(beforeUndo + 2, assets.Session.Transactions.UndoCount);
        Assert.Equal("10", vm.SelectedRowFields.First(f => f.Column == "Stat1Min").Value);
        Assert.Equal("24", vm.SelectedRowFields.First(f => f.Column == "Stat1Max").Value);
    }

    // 9. P1/P2 (BUG-R2-003): RefreshActiveViewAfterUndoRedo reloads GraphEditor even when another section is active
    [Fact]
    public void MainWindowViewModel_RefreshActiveViewAfterUndoRedo_ReloadsGraphWhenInactiveSection()
    {
        var psg = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16],
            Roots: [100],
            Groups: [new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(100, 0, 0, []), new PassiveSkillGraphNode(101, 1, 0, [])])]);

        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-m007"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        ws.WriteAtomic("metadata/passiveskillgraph.psg", PassiveSkillGraphCodec.Instance.Write(psg));
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets);

        mainVm.GraphEditor.LoadGraphByPath("metadata/passiveskillgraph.psg");
        AssetOperationResult<PsgInspectResult> editRes = assets.Psg.Edit(
            "metadata/passiveskillgraph.psg",
            new PsgEditRequest("add_root", NodeId: 101));
        Assert.True(editRes.Ok, editRes.ErrorMessage);
        mainVm.GraphEditor.ReloadCurrentGraphPreservingView();
        Assert.Equal(2, mainVm.GraphEditor.Nodes.Count(n => n.IsRoot));

        // Switch away from GraphsLayouts before calling ExecuteUndo
        mainVm.ActiveSection = EditorWorkspaceSection.ObjectsGeal;
        mainVm.ExecuteUndo();
        Assert.Equal(1, mainVm.GraphEditor.Nodes.Count(n => n.IsRoot));
    }

    // 10. P2 (BUG-W2R2-003): AssetReferenceIndexService prioritizes metadata/statdescriptions/
    [Fact]
    public void AssetReferenceIndexService_PrioritizesStatDescriptions_OverAlphabeticalCutoff()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 1600; i++)
        {
            files[$"art/aaa_{i:D4}.txt"] = Encoding.UTF8.GetBytes("unrelated filler");
        }
        files["metadata/statdescriptions/life.txt"] = Encoding.UTF8.GetBytes("description\n\t1 base_maximum_life\n");

        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-ref-idx"), new FakeStockArchive(files), allowWrites: false);
        var idx = new AssetReferenceIndexService(ws);

        AssetUsageReport report = idx.FindUsages("base_maximum_life", includeStock: true, maxResults: 50);
        Assert.Contains(report.Hits, h => h.VirtualPath.Equals("metadata/statdescriptions/life.txt", StringComparison.OrdinalIgnoreCase));
    }
}
