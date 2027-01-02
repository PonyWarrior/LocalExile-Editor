using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave5RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave5RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave5-reg-" + Guid.NewGuid().ToString("N"));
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

    private static byte[] EncodeUtf16(string text)
        => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];

    // 1. P1 (BUG-W3R2-002): Single atomic CommitSingleFile for multi-cell DAT64 row edit + paired StatNMin<=StatNMax validation + single Undo
    [Fact]
    public void DataTable_EditDatRow_AtomicSingleTransaction_AndSingleUndoRevertsAllFields()
    {
        string schemaDir = Path.Combine(_tempRoot, "schema");
        Directory.CreateDirectory(schemaDir);
        string schemaJson = """
            {
              "version": 6,
              "tables": [
                {
                  "validFor": 3,
                  "name": "Mods",
                  "columns": [
                    { "name": "Id", "type": "string", "unique": true },
                    { "name": "Stat1Min", "type": "i32" },
                    { "name": "Stat1Max", "type": "i32" }
                  ]
                }
              ]
            }
            """;
        File.WriteAllText(Path.Combine(schemaDir, "schema.min.json"), schemaJson);

        Dat64TableSchema schema = Dat64SchemaRegistry.LoadFromJson(schemaJson).Tables["Mods"];
        byte[] datBytes = BuildTestDatTable(schema, (patcher, row) =>
        {
            patcher.SetStringFresh(row, 0, "TestMod1");
            Dat64TablePatcher.WriteInt32(row, 8, 10);
            Dat64TablePatcher.WriteInt32(row, 12, 24);
        });

        string wsDir = Path.Combine(_tempRoot, "ws-dat-atomic");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["data/mods.datc64"] = datBytes,
        }), allowWrites: true);
        using var assets = new AssetService(ws);

        // Invalid staged range must fail without writing or pushing undo history
        AssetOperationResult<DatRowEditResult> badRes = assets.Data.EditDatRow(
            "data/mods.datc64",
            0,
            [
                new DatRowCellEdit("Stat1Min", "150"),
                new DatRowCellEdit("Stat1Max", "120"),
            ],
            schemaDir: schemaDir);
        Assert.False(badRes.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, badRes.ErrorCode);
        Assert.Equal(0, assets.Session.Transactions.UndoCount);

        // Valid paired range shift (10..24) -> (100..120) must commit in ONE transaction
        AssetOperationResult<DatRowEditResult> okRes = assets.Data.EditDatRow(
            "data/mods.datc64",
            0,
            [
                new DatRowCellEdit("Stat1Min", "100"),
                new DatRowCellEdit("Stat1Max", "120"),
            ],
            schemaDir: schemaDir);
        Assert.True(okRes.Ok, okRes.ErrorMessage);
        Assert.Equal(1, assets.Session.Transactions.UndoCount);

        Dat64Table afterEdit = Dat64Table.Parse(ws.ReadBytes("data/mods.datc64", out _), utf32Strings: false);
        Assert.Equal(100, BitConverter.ToInt32(afterEdit.GetRowSpan(0).Slice(8, 4)));
        Assert.Equal(120, BitConverter.ToInt32(afterEdit.GetRowSpan(0).Slice(12, 4)));

        // Single undo reverts BOTH fields on disk
        AssetOperationResult<UndoRedoResult> undoRes = assets.Undo();
        Assert.True(undoRes.Ok, undoRes.ErrorMessage);
        Assert.Equal(0, assets.Session.Transactions.UndoCount);

        Dat64Table afterUndo = Dat64Table.Parse(ws.ReadBytes("data/mods.datc64", out _), utf32Strings: false);
        Assert.Equal(10, BitConverter.ToInt32(afterUndo.GetRowSpan(0).Slice(8, 4)));
        Assert.Equal(24, BitConverter.ToInt32(afterUndo.GetRowSpan(0).Slice(12, 4)));
    }

    // 2. P2 (BUG-W4R2-001): UiService.ValidateNumericProperties allows PoE layout expressions, flags invalid literals
    [Fact]
    public void UiService_ValidateNumericProperties_AllowsLayoutExpressions_FlagsInvalidLiterals()
    {
        using var ws = new EditorWorkspace(
            Path.Combine(_tempRoot, "ws-ui-expr"),
            new FakeStockArchive(new Dictionary<string, byte[]>()),
            allowWrites: true);
        using var assets = new AssetService(ws);

        string uiSource = """
            <DEFINITIONS>
            const $Pad = 12;
            <LAYOUT>
            begin Frame
            	id = "root";
            	x = $Pad;
            	y = :height - 40;
            	width = Sizes[0] + 10;
            	height = parent.height / 2;
            	border = auto;
            	drop_height = min(100, 200);
            	begin Label
            		id = "bad1";
            		font_size = "abc";
            		width = "not_a_number";
            	end
            end
            """;
        ws.WriteAtomic("art/ui/expr.ui", EncodeUtf16(uiSource));

        UiInspectResult inspected = assets.Ui.Inspect("art/ui/expr.ui");
        var ui007 = inspected.Diagnostics.Where(d => d.Code == "UI007").ToList();
        Assert.Equal(2, ui007.Count);
        Assert.Contains(ui007, d => d.Message.Contains("font_size", StringComparison.Ordinal));
        Assert.Contains(ui007, d => d.Message.Contains("width", StringComparison.Ordinal));
    }

    // 3. P1: GraphService native grid coordinates for .dgr/.tgr + GUI/CLI byte-identical output
    [Fact]
    public void GraphService_TerrainCoords_NativeGrid_GuiAndCliByteIdentical()
    {
        string dgrContent =
            "version 19\n" +
            "Size: 20 20\n" +
            "MasterFile: \"Metadata/Terrain/test.tsi\"\n" +
            "Nodes: 2\n" +
            "Edges: 1\n" +
            "\"\"\n" +
            "Default%: 0 0 0\n" +
            "10 20 1 0 \"room_a\" (any) 0 100 0 N\n" +
            "30 40 1 0 \"room_b\" (any) 0 100 0 N\n" +
            "0 1 0 100 0 \"\" 0 0 \"\" 0 100 0 I N 1\n";
        byte[] stockBytes = Encoding.ASCII.GetBytes(dgrContent);

        string wsCli = Path.Combine(_tempRoot, "ws-dgr-cli");
        using var cliWorkspace = new EditorWorkspace(wsCli, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["metadata/terrain/test.dgr"] = stockBytes,
        }), allowWrites: true);
        using var cliAssets = new AssetService(cliWorkspace);

        GraphDocumentResult inspected = cliAssets.Graph.Inspect("metadata/terrain/test.dgr");
        Assert.Equal(10, inspected.Nodes[0].X);
        Assert.Equal(20, inspected.Nodes[0].Y);

        // Move node 0 to exact native grid coords (12, 25) — must NOT divide by 140/110 into (0, 0)
        AssetOperationResult<GraphDocumentResult> cliEdit = cliAssets.Graph.Edit(
            "metadata/terrain/test.dgr",
            new GraphEditRequest("move_node", NodeId: "0", X: 12, Y: 25));
        Assert.True(cliEdit.Ok, cliEdit.ErrorMessage);
        Assert.Equal(12, cliEdit.Data!.Nodes[0].X);
        Assert.Equal(25, cliEdit.Data.Nodes[0].Y);
        byte[] cliBytes = cliWorkspace.ReadBytes("metadata/terrain/test.dgr", out _);

        // Same edit via GUI GraphViewModel
        string wsGui = Path.Combine(_tempRoot, "ws-dgr-gui");
        using var guiWorkspace = new EditorWorkspace(wsGui, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["metadata/terrain/test.dgr"] = stockBytes,
        }), allowWrites: true);
        using var guiAssets = new AssetService(guiWorkspace);
        var vm = new GraphViewModel(guiAssets, static () => { });
        vm.LoadGraphByPath("metadata/terrain/test.dgr");

        GraphNodeViewModel node0 = vm.Nodes[0];
        double dx = (12.0 - node0.RawX) * vm.SpatialDisplayScale;
        double dy = (25.0 - node0.RawY) * vm.SpatialDisplayScale;
        vm.DragNodeTo(node0, node0.X + dx, node0.Y + dy);
        vm.CommitNodeMove(node0);

        byte[] guiBytes = guiWorkspace.ReadBytes("metadata/terrain/test.dgr", out _);
        Assert.Equal(cliBytes, guiBytes);
    }

    // 4. P1: .rs files supported in StructuredAssetInspectorViewModel
    [Fact]
    public void StructuredAssetInspector_SupportsRsFiles()
    {
        byte[] rsBytes = Encoding.UTF8.GetBytes("room_set_header\nentry_one\n");
        string wsDir = Path.Combine(_tempRoot, "ws-rs");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["metadata/terrain/sample.rs"] = rsBytes,
        }), allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new StructuredAssetInspectorViewModel(assets, static () => { });

        Assert.Contains(vm.Assets, a => a.VirtualPath.EndsWith(".rs", StringComparison.OrdinalIgnoreCase));
        vm.LoadAssetByPath("metadata/terrain/sample.rs");
        Assert.NotEmpty(vm.FilteredFields);
        Assert.Contains("append_line", vm.AvailableActions);

        vm.SelectedAction = "append_line";
        vm.EditValueInput = "entry_two";
        Assert.True(vm.TryApplyStructuredEdit(), vm.StatusMessage);
        string updated = Encoding.Unicode.GetString(ws.ReadBytes("metadata/terrain/sample.rs", out _));
        Assert.Contains("entry_two", updated, StringComparison.Ordinal);
    }

    // 5. P1: Single Undo after CommitNodeMove + SaveToWorkspace(), and Undo/Redo updates GraphEditor.StatusMessage
    [Fact]
    public void GraphViewModel_SaveToWorkspace_IsNoOpWhenAlreadySaved_AndUndoUpdatesStatus()
    {
        string dgrContent =
            "version 19\n" +
            "Size: 10 10\n" +
            "MasterFile: \"Metadata/Terrain/single.tsi\"\n" +
            "Nodes: 1\n" +
            "Edges: 0\n" +
            "\"\"\n" +
            "Default%: 0 0 0\n" +
            "2 3 0 \"room_a\" (any) 0 100 0 N\n";
        string wsDir = Path.Combine(_tempRoot, "ws-single-undo");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["metadata/terrain/single.dgr"] = Encoding.ASCII.GetBytes(dgrContent),
        }), allowWrites: true);
        using var assets = new AssetService(ws);
        using var main = new MainWindowViewModel(assets);

        main.GraphEditor.LoadGraphByPath("metadata/terrain/single.dgr");
        GraphNodeViewModel node = main.GraphEditor.Nodes[0];
        main.GraphEditor.DragNodeTo(node, node.X + main.GraphEditor.SpatialDisplayScale, node.Y);
        main.GraphEditor.CommitNodeMove(node);
        Assert.Equal(1, assets.Session.Transactions.UndoCount);

        // SaveToWorkspace must be a no-op because disk already matches current bytes
        main.GraphEditor.SaveToWorkspace();
        Assert.Equal(1, assets.Session.Transactions.UndoCount);

        // Switch away from GraphsLayouts, run Undo -> GraphEditor.StatusMessage must still update
        main.ActiveSection = EditorWorkspaceSection.DataSqlite;
        main.ExecuteUndo();
        Assert.StartsWith("Undid ", main.GraphEditor.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(0, assets.Session.Transactions.UndoCount);

        main.ExecuteRedo();
        Assert.StartsWith("Redid ", main.GraphEditor.StatusMessage, StringComparison.Ordinal);
        Assert.Equal(1, assets.Session.Transactions.UndoCount);
    }

    // 6. P2: ArmGridPreviewService wired into StructuredAssetInspectorViewModel & AXAML
    [Fact]
    public void StructuredAssetInspector_PopulatesArmGridPreview()
    {
        byte[] armBytes = Encoding.Unicode.GetBytes("version 28\n1\n\"wall_a\"\nk 2 2 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0 0\nn s\no f 0\n");
        string wsDir = Path.Combine(_tempRoot, "ws-arm");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["metadata/terrain/room.arm"] = armBytes,
        }), allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new StructuredAssetInspectorViewModel(assets, static () => { });

        vm.LoadAssetByPath("metadata/terrain/room.arm");
        Assert.True(vm.HasArmGridPreview, vm.StatusMessage);
        Assert.NotEmpty(vm.ArmAsciiPreview);
        Assert.NotEmpty(vm.ArmGridSummary);

        string axamlPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "LocalExile.Editor.App", "Views", "StructuredAssetInspectorView.axaml"));
        string axaml = File.ReadAllText(axamlPath);
        Assert.Contains("Binding ArmAsciiPreview", axaml, StringComparison.Ordinal);
        Assert.Contains("Binding HasArmGridPreview", axaml, StringComparison.Ordinal);
    }

    // 7. P2: CLI Program.cs malformed JSON --value returns ERR_VALIDATION_FAILED
    [Fact]
    public async Task Cli_MalformedJsonValue_ReturnsValidationFailed()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-cli-json");
        Directory.CreateDirectory(wsDir);
        string envPath = Path.Combine(wsDir, "test.env");
        File.WriteAllText(envPath, "{\"a\":1}");

        string cliDll = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "LocalExile.Editor.Cli", "bin", "Debug", "net10.0", "le-editor.dll"));
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(cliDll);
        foreach (string arg in new[]
        {
            "env", "patch", "test.env",
            "--workspace", wsDir,
            "--allow-writes",
            "--json-path", "a",
            "--value", "{bad_json",
        })
        {
            psi.ArgumentList.Add(arg);
        }

        using System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();

        Assert.NotEqual(0, proc.ExitCode);
        using JsonDocument doc = JsonDocument.Parse(stdout);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal(EditorErrorCodes.ValidationFailed, doc.RootElement.GetProperty("errorCode").GetString());
    }

    // 8. P2: Dry-run returns mutated: []
    [Fact]
    public void CommitSingleFile_DryRun_ReturnsEmptyMutatedArray()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-dryrun");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["metadata/terrain/env.env"] = Encoding.UTF8.GetBytes("{\"a\":1}"),
        }), allowWrites: true);
        using var assets = new AssetService(ws);

        AssetOperationResult<TerrainInspectResult> res = assets.Terrain.Edit(
            "metadata/terrain/env.env",
            new TerrainEditRequest("set_json_path", JsonPath: "a", Value: JsonDocument.Parse("2").RootElement.Clone()),
            dryRun: true);

        Assert.True(res.Ok, res.ErrorMessage);
        Assert.True(res.DryRun);
        Assert.NotNull(res.Mutated);
        Assert.Empty(res.Mutated);
    }

    // 9. P2: GraphViewModel.AddNodeAt status reports actual saved coordinates
    [Fact]
    public void GraphViewModel_AddNodeAt_ReportsSavedCoordinates()
    {
        string dgrContent =
            "version 19\n" +
            "Size: 20 20\n" +
            "MasterFile: \"Metadata/Terrain/add.tsi\"\n" +
            "Nodes: 1\n" +
            "Edges: 0\n" +
            "\"\"\n" +
            "Default%: 0 0 0\n" +
            "5 5 0 \"room_0\" (any) 0 100 0 N\n";
        string wsDir = Path.Combine(_tempRoot, "ws-addnode-status");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["metadata/terrain/add.dgr"] = Encoding.ASCII.GetBytes(dgrContent),
        }), allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });
        vm.LoadGraphByPath("metadata/terrain/add.dgr");

        string? newId = vm.AddNodeAt(123.4, -56.7, labelOverride: "vault");
        Assert.NotNull(newId);
        Assert.NotNull(vm.SelectedNode);
        string expectedCoords = $"({vm.SelectedNode!.RawX:0.#}, {vm.SelectedNode.RawY:0.#})";
        Assert.Contains(expectedCoords, vm.StatusMessage, StringComparison.Ordinal);
    }

    // 10. P2: GraphViewModel lists all non-PSG graph files without limit: 200 cap
    [Fact]
    public void GraphViewModel_ListsAllNonPsgGraphs_NoLimit200Cap()
    {
        var files = new Dictionary<string, byte[]>();
        byte[] dummyDgr = Encoding.ASCII.GetBytes("version 1\nsize 1 1\n0\n0\n");
        for (int i = 0; i < 250; i++)
        {
            files[$"metadata/terrain/g_{i:D3}.dgr"] = dummyDgr;
        }

        string wsDir = Path.Combine(_tempRoot, "ws-many-dgr");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(files), allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        vm.ActiveExtensionFilter = "All";
        Assert.Equal(250, vm.GraphAssets.Count);

        vm.ActiveExtensionFilter = ".dgr";
        Assert.Equal(250, vm.GraphAssets.Count);
    }

    // 11. P2: TerrainService.Edit "remove_key" guards missing intermediate JSON segments
    [Fact]
    public void TerrainService_EditEnv_RemoveKey_MissingIntermediate_ThrowsNotFound()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-env-remove-key");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>
        {
            ["metadata/terrain/test.env"] = Encoding.UTF8.GetBytes("{\"existing\":1}"),
        }), allowWrites: true);
        using var assets = new AssetService(ws);

        EditorException ex = Assert.Throws<EditorException>(() =>
            assets.Terrain.Edit(
                "metadata/terrain/test.env",
                new TerrainEditRequest("remove_key", JsonPath: "missing.nested.leaf")));

        Assert.Equal(EditorErrorCodes.NotFound, ex.ErrorCode);
    }
}
