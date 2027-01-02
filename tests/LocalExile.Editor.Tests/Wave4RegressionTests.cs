using System.Text;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave4RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave4RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave4-reg-" + Guid.NewGuid().ToString("N"));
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

    // 1. P1 (BUG-W3R2-001 + Wave 4 #1): 50k .mat files must NOT starve .ui/.ot/.it/.ao/.env/.geal
    [Fact]
    public void ListFilesByExtensions_DoesNotStarveStructuredFormatsUnder50kMatFiles()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 50_050; i++)
        {
            files[$"art/mat_{i:D5}.mat"] = Encoding.UTF8.GetBytes("{}");
        }

        files["art/ui/hud.ui"] = Encoding.Unicode.GetBytes("<DEFINITIONS>\n<LAYOUT>\nbegin Frame\n\tid = \"root\"\nend\n");
        files["metadata/entity.ot"] = Encoding.UTF8.GetBytes("version 2\nBase\n{\n}\n");
        files["metadata/item.it"] = Encoding.UTF8.GetBytes("version 2\nBase\n{\n}\n");
        files["metadata/actor.ao"] = Encoding.UTF8.GetBytes("version 2\nBase\n{\n}\n");
        files["metadata/area.env"] = Encoding.UTF8.GetBytes("{}");
        files["metadata/script.geal"] = Encoding.UTF8.GetBytes("OnLoad();");

        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-50k"), new FakeStockArchive(files), allowWrites: true);
        using var assets = new AssetService(ws);

        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mat", ".ui", ".ot", ".it", ".ao", ".env", ".geal" };

        // Finite 50k cap interleaves per extension so rarer formats appear.
        IReadOnlyList<WorkspaceFileEntry> capped = ws.ListFilesByExtensions(exts, limit: 50000);
        Assert.Equal(50000, capped.Count);
        Assert.Contains(capped, f => f.VirtualPath.Equals("art/ui/hud.ui", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capped, f => f.VirtualPath.Equals("metadata/entity.ot", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capped, f => f.VirtualPath.Equals("metadata/item.it", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capped, f => f.VirtualPath.Equals("metadata/actor.ao", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capped, f => f.VirtualPath.Equals("metadata/area.env", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capped, f => f.VirtualPath.Equals("metadata/script.geal", StringComparison.OrdinalIgnoreCase));

        // StructuredAssetInspectorViewModel uses int.MaxValue so all 50,056 files appear.
        var vm = new StructuredAssetInspectorViewModel(assets, () => { });
        Assert.Equal(50_056, vm.Assets.Count);
    }

    // 2. P1 (BUG-W3R2-002): SquashSince persists squashed transaction to transactions.json and single Undo reverts both fields
    [Fact]
    public void DataTableEditor_SquashSince_PersistsToTransactionsJson_AndSingleUndoRevertsBothStatFields()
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

        string wsDir = Path.Combine(_tempRoot, "ws-squash");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        ws.WriteAtomic("data/mods.datc64", datBytes);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets);
        DataTableEditorViewModel vm = mainVm.DataTableEditor;

        vm.SelectedDatabase = "data/mods.datc64";
        Assert.NotNull(vm.SelectedRow);

        DataTableRowField minField = Assert.Single(vm.SelectedRowFields, f => f.Column == "Stat1Min");
        DataTableRowField maxField = Assert.Single(vm.SelectedRowFields, f => f.Column == "Stat1Max");
        minField.Value = "100";
        maxField.Value = "120";
        vm.ApplyRowChangesCommand.Execute(null);

        Assert.Equal(1, assets.Session.Transactions.UndoCount);

        string ledgerPath = Path.Combine(wsDir, ".le-editor-history", "transactions.json");
        Assert.True(File.Exists(ledgerPath));
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(ledgerPath)))
        {
            JsonElement entries = doc.RootElement.GetProperty("entries");
            Assert.Equal(1, entries.GetArrayLength());
            string desc = entries[0].GetProperty("description").GetString()!;
            Assert.StartsWith("dat_edit_row:", desc, StringComparison.Ordinal);
        }

        // Single MainWindowViewModel.UndoCommand reverts both Stat1Min and Stat1Max on disk and in UI.
        mainVm.UndoCommand.Execute(null);

        Assert.Equal("10", Assert.Single(vm.SelectedRowFields, f => f.Column == "Stat1Min").Value);
        Assert.Equal("24", Assert.Single(vm.SelectedRowFields, f => f.Column == "Stat1Max").Value);
    }

    // 3. P2 (BUG-W3R2-003): Empty/whitespace GEAL snippets rejected; missing semicolon gets hint
    [Fact]
    public void GealValidator_RejectsEmptyAndMissingSemicolon_WithHelpfulMessage()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-geal"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new StructuredAssetInspectorViewModel(assets, () => { });

        vm.GealSnippetInput = "   ";
        vm.ValidateGealSnippet();
        Assert.StartsWith("INVALID", vm.GealSnippetOutput, StringComparison.OrdinalIgnoreCase);

        vm.GealSnippetInput = "OnLoad()";
        vm.ValidateGealSnippet();
        Assert.StartsWith("INVALID", vm.GealSnippetOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(";", vm.GealSnippetOutput, StringComparison.Ordinal);

        vm.GealSnippetInput = "OnLoad();";
        vm.ValidateGealSnippet();
        Assert.StartsWith("VALID", vm.GealSnippetOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INVALID", vm.GealSnippetOutput, StringComparison.OrdinalIgnoreCase);
    }

    // 4. P2 (BUG-W3R2-004): SelectedAction preserved across edit reloads
    [Fact]
    public void StructuredAssetInspector_PreservesSelectedActionAcrossReload()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-action"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);
        ws.WriteAtomic("art/ui/test.ui", EncodeUtf16("<DEFINITIONS>\n<LAYOUT>\nbegin Frame\n\tid = \"root\";\n\tx = 10;\nend\n"));

        var vm = new StructuredAssetInspectorViewModel(assets, () => { });
        vm.LoadAssetByPath("art/ui/test.ui");
        vm.SelectedAction = "set_const";
        vm.EditKeyInput = "$Gap";
        vm.EditValueInput = "8";
        Assert.True(vm.TryApplyStructuredEdit());
        Assert.Equal("set_const", vm.SelectedAction);
    }

    // 5 & 13. P1/P2: Diagnostics ListBox and Save & Hot-Reload command wired in Inspector AXAML + VM
    [Fact]
    public async Task StructuredAssetInspector_WiresSaveAndHotReload_AndAxamlBindsDiagnostics()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-hotreload"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);
        int hotReloadCalls = 0;

        var vm = new StructuredAssetInspectorViewModel(assets, () => { }, () =>
        {
            hotReloadCalls++;
            return Task.CompletedTask;
        });

        vm.SaveAndHotReloadCommand.Execute(null);
        await Task.Delay(50);
        Assert.Equal(1, hotReloadCalls);

        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        string axamlPath = Path.Combine(repoRoot, "src", "LocalExile.Editor.App", "Views", "StructuredAssetInspectorView.axaml");
        string axaml = File.ReadAllText(axamlPath);
        Assert.Contains("ItemsSource=\"{Binding Diagnostics}\"", axaml, StringComparison.Ordinal);
        Assert.Contains("Command=\"{Binding SaveAndHotReloadCommand}\"", axaml, StringComparison.Ordinal);
    }

    // 6, 7, 10, 11, 12. UiService Wave 4 fixes
    [Fact]
    public void UiService_Wave4Fixes_ConstOrder_RootGuard_MalformedValidation_RemovePropertyNotFound_NumericWarning()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-ui"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);

        string uiSource = """
            <DEFINITIONS>
            const $Alpha = 1;
            <LAYOUT>
            begin Frame
            	id = "root";
            	x = 10;
            	begin Label
            		id = "child";
            		font_size = "abc";
            	end
            end
            """;
        ws.WriteAtomic("art/ui/panel.ui", EncodeUtf16(uiSource));

        // 12. Non-numeric warning on font_size
        UiInspectResult inspected = assets.Ui.Inspect("art/ui/panel.ui");
        Assert.Contains(inspected.Diagnostics, d => d.Code == "UI007" && d.Severity == "warning" && d.Message.Contains("font_size", StringComparison.Ordinal));

        // 6. set_const inserts inside <DEFINITIONS> (after $Alpha), not index 0
        AssetOperationResult<UiInspectResult> constRes = assets.Ui.Edit(
            "art/ui/panel.ui",
            new UiEditRequest("set_const", ConstName: "$Beta", Value: "2"));
        Assert.True(constRes.Ok, constRes.ErrorMessage);
        Assert.Equal("section", constRes.Data!.Items[0].Kind);
        Assert.Equal("DEFINITIONS", constRes.Data.Items[0].Name);
        Assert.Equal("$Alpha", constRes.Data.Items[1].Name);
        Assert.Equal("$Beta", constRes.Data.Items[2].Name);

        // 11. remove_property on missing key returns NotFound
        EditorException missingPropEx = Assert.Throws<EditorException>(() =>
            assets.Ui.Edit("art/ui/panel.ui", new UiEditRequest("remove_property", ControlId: "root", Key: "does_not_exist")));
        Assert.Equal(EditorErrorCodes.NotFound, missingPropEx.ErrorCode);

        // 7. remove_control on root control fails without Force, succeeds with Force = true
        EditorException rootGuardEx = Assert.Throws<EditorException>(() =>
            assets.Ui.Edit("art/ui/panel.ui", new UiEditRequest("remove_control", ControlId: "root", Force: false)));
        Assert.Equal(EditorErrorCodes.Conflict, rootGuardEx.ErrorCode);

        AssetOperationResult<UiInspectResult> forcedRemove = assets.Ui.Edit(
            "art/ui/panel.ui",
            new UiEditRequest("remove_control", ControlId: "root", Force: true));
        Assert.True(forcedRemove.Ok, forcedRemove.ErrorMessage);

        // 10. Malformed .ui throws ValidationFailed (not raw InvalidDataException / InternalError)
        ws.WriteAtomic("art/ui/broken.ui", EncodeUtf16("begin Frame\n\tid = \"unclosed\"\n"));
        EditorException malformedEx = Assert.Throws<EditorException>(() => assets.Ui.Inspect("art/ui/broken.ui"));
        Assert.Equal(EditorErrorCodes.ValidationFailed, malformedEx.ErrorCode);
    }

    // 8. P1: TryApplyStructuredEdit returns false on failed edit
    [Fact]
    public void StructuredAssetInspector_TryApplyStructuredEdit_ReturnsFalseOnFailure()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-fail"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        using var assets = new AssetService(ws);
        ws.WriteAtomic("art/ui/panel.ui", EncodeUtf16("<DEFINITIONS>\n<LAYOUT>\nbegin Frame\n\tid = \"root\";\nend\n"));

        var vm = new StructuredAssetInspectorViewModel(assets, () => { });
        vm.LoadAssetByPath("art/ui/panel.ui");
        vm.SelectedAction = "remove_control";
        vm.TargetScopeInput = "root";
        Assert.False(vm.TryApplyStructuredEdit());
        Assert.Contains("force", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    // 9. P1: WorkspacePreflightService emits UI002 warning for unknown control types
    [Fact]
    public void WorkspacePreflightService_ReportsUi002Warning()
    {
        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws-preflight"), new FakeStockArchive(new Dictionary<string, byte[]>()), allowWrites: true);
        ws.WriteAtomic("art/ui/unknown.ui", EncodeUtf16("<LAYOUT>\nbegin TotallyFakeControl\n\tid = \"c1\";\nend\n"));

        var preflight = new WorkspacePreflightService(ws);
        PreflightReport report = preflight.ValidateWorkspace();
        Assert.Contains(report.Issues, i => i.Severity == "warning" && i.Message.Contains("UI002", StringComparison.Ordinal));
    }

    private static byte[] EncodeUtf16(string text)
    {
        byte[] bom = [0xFF, 0xFE];
        byte[] body = Encoding.Unicode.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        byte[] result = new byte[bom.Length + body.Length];
        bom.CopyTo(result, 0);
        body.CopyTo(result, bom.Length);
        return result;
    }
}
