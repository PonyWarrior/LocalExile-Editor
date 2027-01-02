using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave2RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave2RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave2-reg-" + Guid.NewGuid().ToString("N"));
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

    private static byte[] BuildMinimalPsg(params PassiveSkillGraphGroup[] groups)
    {
        var doc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16, 16, 40, 72, 72],
            Roots: groups.Length > 0 && groups[0].Nodes.Count > 0 ? [groups[0].Nodes[0].Id] : [],
            Groups: groups);
        return PassiveSkillGraphCodec.Instance.Write(doc);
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

    // Bug 1 (P0): EditorWorkspace.ListFilesByExtensions supports limit up to 50000
    [Fact]
    public void EditorWorkspace_ListFilesByExtensions_AllowsUpTo50000()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 5100; i++)
        {
            files[$"data/table_{i:D5}.datc64"] = [0, 0, 0, 0, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB];
        }

        using var ws = new EditorWorkspace(Path.Combine(_tempRoot, "ws1"), new FakeStockArchive(files), allowWrites: false);
        var datExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".datc64" };

        IReadOnlyList<WorkspaceFileEntry> listed = ws.ListFilesByExtensions(datExts, limit: 50000, includeStock: true);
        Assert.Equal(5100, listed.Count);
    }

    // Bug 2 (P1): IsDatColumnReadOnly marks IsArray columns (including ForeignRow[]) read-only
    [Fact]
    public void DataTableEditorViewModel_ArrayColumns_AreReadOnly()
    {
        string wsDir = Path.Combine(_tempRoot, "ws2");
        Directory.CreateDirectory(Path.Combine(wsDir, "data"));

        Dat64SchemaRegistry reg = Dat64SchemaRegistry.LoadDefault329();
        Assert.True(reg.Tables.TryGetValue("BaseItemTypes", out Dat64TableSchema? schema) && schema is not null);

        byte[] datBytes = BuildTestDatTable(schema, (patcher, row) =>
        {
            if (schema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol) && idCol is not null)
            {
                patcher.SetStringFresh(row, idCol.Offset, "Metadata/Items/Test");
            }
        });

        File.WriteAllBytes(Path.Combine(wsDir, "data", "baseitemtypes.datc64"), datBytes);

        using var ws = new EditorWorkspace(wsDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new DataTableEditorViewModel(assets, static () => { });

        vm.SelectedDatabase = "data/baseitemtypes.datc64";
        Assert.True(vm.IsDatMode);
        Assert.NotNull(vm.SelectedRow);

        DataTableRowField? implicitModsField = vm.SelectedRowFields
            .FirstOrDefault(f => string.Equals(f.Column, "Implicit_ModsKeys", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(implicitModsField);
        Assert.True(implicitModsField!.IsReadOnly);
    }

    // Bug 3 (P1): EditDatCell rejects identity/PK/HASH32/Stats.Id columns unless force=true
    [Fact]
    public void DataTableService_EditDatCell_GuardsIdentityColumnsUnlessForce()
    {
        string wsDir = Path.Combine(_tempRoot, "ws3");
        Directory.CreateDirectory(Path.Combine(wsDir, "data"));

        Dat64SchemaRegistry reg = Dat64SchemaRegistry.LoadDefault329();
        Assert.True(reg.Tables.TryGetValue("Stats", out Dat64TableSchema? statsSchema) && statsSchema is not null);

        byte[] statsBytes = BuildTestDatTable(statsSchema, (patcher, row) =>
        {
            if (statsSchema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol) && idCol is not null)
            {
                patcher.SetStringFresh(row, idCol.Offset, "base_maximum_life");
            }
        });

        File.WriteAllBytes(Path.Combine(wsDir, "data", "stats.datc64"), statsBytes);

        using var ws = new EditorWorkspace(wsDir, allowWrites: true);
        using var assets = new AssetService(ws);

        AssetOperationResult<DatCellEditResult> blocked = assets.Data.EditDatCell(
            "data/stats.datc64", 0, "Id", "new_stat_id", dryRun: true, force: false);
        Assert.False(blocked.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, blocked.ErrorCode);
        Assert.NotNull(blocked.Diagnostics);
        Assert.Contains(blocked.Diagnostics!, d => d.Code == "DAT_IDENTITY_COLUMN");

        AssetOperationResult<DatCellEditResult> forced = assets.Data.EditDatCell(
            "data/stats.datc64", 0, "Id", "new_stat_id", dryRun: true, force: true);
        Assert.True(forced.Ok);
    }

    // Bug 4 (P1): EditDatCell validates Mods.datc64 paired StatNMin <= StatNMax
    [Fact]
    public void DataTableService_EditDatCell_RejectsModsStatMinGreaterThanMax()
    {
        string wsDir = Path.Combine(_tempRoot, "ws4");
        Directory.CreateDirectory(Path.Combine(wsDir, "data"));

        Dat64SchemaRegistry reg = Dat64SchemaRegistry.LoadDefault329();
        Assert.True(reg.Tables.TryGetValue("Mods", out Dat64TableSchema? modsSchema) && modsSchema is not null);
        Assert.True(modsSchema.TryResolveColumn("Stat1Min", out Dat64ColumnSchema? minCol) && minCol is not null);
        Assert.True(modsSchema.TryResolveColumn("Stat1Max", out Dat64ColumnSchema? maxCol) && maxCol is not null);

        byte[] modsBytes = BuildTestDatTable(modsSchema, (_, row) =>
        {
            Dat64TablePatcher.WriteInt32(row, minCol.Offset, 10);
            Dat64TablePatcher.WriteInt32(row, maxCol.Offset, 20);
        });

        File.WriteAllBytes(Path.Combine(wsDir, "data", "mods.datc64"), modsBytes);

        using var ws = new EditorWorkspace(wsDir, allowWrites: true);
        using var assets = new AssetService(ws);

        AssetOperationResult<DatCellEditResult> bad = assets.Data.EditDatCell(
            "data/mods.datc64", 0, "Stat1Min", "30", dryRun: true);
        Assert.False(bad.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, bad.ErrorCode);
        Assert.NotNull(bad.Diagnostics);
        Assert.Contains(bad.Diagnostics!, d => d.Code == "DAT_STAT_RANGE");

        AssetOperationResult<DatCellEditResult> ok = assets.Data.EditDatCell(
            "data/mods.datc64", 0, "Stat1Min", "15", dryRun: true);
        Assert.True(ok.Ok);
    }

    // Bug 5 (P1): AssetReferenceIndexService uses category budgets so hits span DAT and text
    [Fact]
    public void AssetReferenceIndexService_FindUsages_SpansDatAndTextCategories()
    {
        string wsDir = Path.Combine(_tempRoot, "ws5");
        Directory.CreateDirectory(Path.Combine(wsDir, "data"));
        Directory.CreateDirectory(Path.Combine(wsDir, "metadata"));

        Dat64SchemaRegistry reg = Dat64SchemaRegistry.LoadDefault329();
        Assert.True(reg.Tables.TryGetValue("Stats", out Dat64TableSchema? statsSchema) && statsSchema is not null);
        Assert.True(statsSchema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol) && idCol is not null);

        var rowBuilders = new Action<Dat64TablePatcher, byte[]>[40];
        for (int i = 0; i < rowBuilders.Length; i++)
        {
            int idx = i;
            rowBuilders[i] = (patcher, row) => patcher.SetStringFresh(row, idCol.Offset, $"base_maximum_life_{idx}");
        }

        File.WriteAllBytes(Path.Combine(wsDir, "data", "stats.datc64"), BuildTestDatTable(statsSchema, rowBuilders));
        File.WriteAllText(Path.Combine(wsDir, "metadata", "sample.txt"), "grants base_maximum_life to player", Encoding.UTF8);

        using var ws = new EditorWorkspace(wsDir, allowWrites: false);
        var index = new AssetReferenceIndexService(ws, reg);

        AssetUsageReport report = index.FindUsages("base_maximum_life", includeStock: false, maxResults: 20);
        Assert.Contains(report.Hits, h => h.VirtualPath.EndsWith(".datc64", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Hits, h => h.VirtualPath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
    }

    // Bug 6 (P2): ApplyDatRowChanges squashes multi-cell edit into one undo step; Dry-Run leaves undo unchanged
    [Fact]
    public void DataTableEditorViewModel_ApplyDatRowChanges_IsSingleAtomicUndoAndSupportsDryRunAndPageSize()
    {
        string wsDir = Path.Combine(_tempRoot, "ws6");
        Directory.CreateDirectory(Path.Combine(wsDir, "data"));

        Dat64SchemaRegistry reg = Dat64SchemaRegistry.LoadDefault329();
        Assert.True(reg.Tables.TryGetValue("Mods", out Dat64TableSchema? modsSchema) && modsSchema is not null);
        Assert.True(modsSchema.TryResolveColumn("Stat1Min", out Dat64ColumnSchema? minCol) && minCol is not null);
        Assert.True(modsSchema.TryResolveColumn("Stat1Max", out Dat64ColumnSchema? maxCol) && maxCol is not null);

        byte[] modsBytes = BuildTestDatTable(modsSchema, (_, row) =>
        {
            Dat64TablePatcher.WriteInt32(row, minCol.Offset, 5);
            Dat64TablePatcher.WriteInt32(row, maxCol.Offset, 10);
        });
        File.WriteAllBytes(Path.Combine(wsDir, "data", "mods.datc64"), modsBytes);

        using var ws = new EditorWorkspace(wsDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new DataTableEditorViewModel(assets, static () => { });

        Assert.Contains(25, vm.DatPageSizeOptions);
        Assert.Contains(100, vm.DatPageSizeOptions);

        vm.SelectedDatabase = "data/mods.datc64";
        DataTableRowField minField = vm.SelectedRowFields.First(f => f.Column == "Stat1Min");
        DataTableRowField maxField = vm.SelectedRowFields.First(f => f.Column == "Stat1Max");

        minField.Value = "6";
        maxField.Value = "12";

        vm.DryRunDatRowChangesCommand.Execute(null);
        Assert.Equal(0, assets.Session.Transactions.UndoCount);
        Assert.Contains("Dry-run OK", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        vm.ApplyRowChangesCommand.Execute(null);
        Assert.Equal(1, assets.Session.Transactions.UndoCount);
    }

    // Bug 7 (P1 / BUG-R2-001): AddPsgNode validates orbit/orbitIndex/group BEFORE creating PassiveSkills row
    [Fact]
    public void GraphService_AddPsgNode_InvalidOrbitOrGroup_DoesNotLeakPassiveSkillsRow()
    {
        string wsDir = Path.Combine(_tempRoot, "ws7");
        Directory.CreateDirectory(Path.Combine(wsDir, "data"));
        Directory.CreateDirectory(Path.Combine(wsDir, "metadata"));

        Dat64SchemaRegistry reg = Dat64SchemaRegistry.LoadDefault329();
        Assert.True(reg.Tables.TryGetValue("PassiveSkills", out Dat64TableSchema? psSchema) && psSchema is not null);
        byte[] psBytes = BuildTestDatTable(psSchema, (patcher, row) =>
        {
            if (psSchema.TryResolveColumn("Id", out Dat64ColumnSchema? idCol) && idCol is not null)
                patcher.SetStringFresh(row, idCol.Offset, "existing_node");
            if (psSchema.TryResolveColumn("PassiveSkillGraphId", out Dat64ColumnSchema? gidCol) && gidCol is not null)
                Dat64TablePatcher.WriteUInt16(row, gidCol.Offset, 100);
        });
        File.WriteAllBytes(Path.Combine(wsDir, "data", "passiveskills.datc64"), psBytes);

        byte[] psgBytes = BuildMinimalPsg(
            new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(100, 0, 0, [])]));
        File.WriteAllBytes(Path.Combine(wsDir, "metadata", "passiveskillgraph.psg"), psgBytes);

        using var ws = new EditorWorkspace(wsDir, allowWrites: true);
        using var assets = new AssetService(ws);

        AssetOperationResult<GraphDocumentResult> badOrbit = assets.Graph.Edit(
            "metadata/passiveskillgraph.psg",
            new GraphEditRequest("add_node", NodeId: "65104", GroupIndex: 0, Orbit: 1, OrbitIndex: 99));
        Assert.False(badOrbit.Ok);

        Dat64Table after = Dat64Table.Parse(File.ReadAllBytes(Path.Combine(wsDir, "data", "passiveskills.datc64")));
        Assert.Equal(1, after.RowCount);
    }

    // Bug 8 (P1 / BUG-R2-002): DeleteInsertedPassiveRowByGraphId removes editor-inserted row from client.db
    [Fact]
    public void ServerPassiveSyncService_DeleteInsertedPassiveRowByGraphId_RemovesTrackedRow()
    {
        string wsDir = Path.Combine(_tempRoot, "ws8");
        Directory.CreateDirectory(wsDir);
        string dbPath = Path.Combine(_tempRoot, "client.db");

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE "Stats" (
                    "_row" INTEGER PRIMARY KEY,
                    "Id" TEXT
                );
                CREATE TABLE "PassiveSkills" (
                    "_row" INTEGER PRIMARY KEY,
                    "Id" TEXT,
                    "Stats" JSON,
                    "Stat1Value" INTEGER,
                    "Stat2Value" INTEGER,
                    "Stat3Value" INTEGER,
                    "Stat4Value" INTEGER,
                    "Stat5Value" INTEGER,
                    "PassiveSkillGraphId" INTEGER,
                    "Name" TEXT
                );
                INSERT INTO "PassiveSkills" ("_row", "Id", "PassiveSkillGraphId", "Name") VALUES (0, 'stock_node', 100, 'Stock');
                """;
            cmd.ExecuteNonQuery();
        }

        var sync = new ServerPassiveSyncService(dbPath, wsDir);
        var inserted = new PassiveSkillEffectInfo(
            RowIndex: 1,
            PassiveSkillGraphId: 65104,
            Id: "custom_keystone_65104",
            Name: "Custom Keystone",
            Role: "Keystone",
            Stats: [],
            MaxStatSlots: 5);

        ServerPassiveSyncResult addRes = sync.SyncPassiveSkillEffect(inserted, allowInsert: true);
        Assert.True(addRes.Synced);

        ServerPassiveResetResult delRes = sync.DeleteInsertedPassiveRowByGraphId(65104);
        Assert.True(delRes.Restored);
        Assert.Equal(1, delRes.RowsRestored);

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=false"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM PassiveSkills;";
            long count = Convert.ToInt64(cmd.ExecuteScalar());
            Assert.Equal(1, count);
        }
    }

    // Bug 9 (P1/P2 / BUG-R2-GUI-001): GraphEditorView toolbar separates Search/Find and NewNodeIdBox onto distinct rows
    [Fact]
    public void GraphEditorView_Axaml_SeparatesSearchAndNewNodeIdRows()
    {
        string axamlPath = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "..", "..", "..", "..", "..",
            "src", "LocalExile.Editor.App", "Views", "GraphEditorView.axaml"));
        Assert.True(File.Exists(axamlPath), $"Missing {axamlPath}");
        string text = File.ReadAllText(axamlPath);

        Assert.Contains("RowDefinitions=\"Auto,6,Auto\"", text, StringComparison.Ordinal);
        int row1Idx = text.IndexOf("Grid.Row=\"2\"", StringComparison.Ordinal);
        Assert.True(row1Idx >= 0);
        Assert.True(text.IndexOf("x:Name=\"NodeSearchBox\"", StringComparison.Ordinal) > row1Idx);
        Assert.True(text.IndexOf("x:Name=\"NewNodeIdBox\"", StringComparison.Ordinal) > row1Idx);
    }

    // Bug 10 (P2 / BUG-R2-003): Standalone GraphViewModel.UndoCommand reverts isRoot=true toggle
    [Fact]
    public void GraphViewModel_UndoCommand_RevertsIsRootToggle()
    {
        string wsDir = Path.Combine(_tempRoot, "ws10");
        Directory.CreateDirectory(wsDir);

        byte[] psgBytes = BuildMinimalPsg(
            new PassiveSkillGraphGroup(0, 0, 0, 0, 0,
            [
                new PassiveSkillGraphNode(10, 0, 0, [20]),
                new PassiveSkillGraphNode(20, 1, 0, [10]),
            ]));
        File.WriteAllBytes(Path.Combine(wsDir, "tree.psg"), psgBytes);

        using var ws = new EditorWorkspace(wsDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        vm.LoadGraphByPath("tree.psg");
        Assert.True(vm.SelectNode("20"));

        vm.EditPropertyKey = "isRoot";
        vm.EditPropertyValue = "true";
        vm.ApplyNodeProperty();

        PassiveSkillGraphDocument afterApply = PassiveSkillGraphCodec.Instance.Parse(
            File.ReadAllBytes(Path.Combine(wsDir, "tree.psg")), "tree.psg");
        Assert.Equal(2, afterApply.Roots.Count);

        Assert.True(vm.UndoCommand.CanExecute(null));
        vm.UndoCommand.Execute(null);

        PassiveSkillGraphDocument afterUndo = PassiveSkillGraphCodec.Instance.Parse(
            File.ReadAllBytes(Path.Combine(wsDir, "tree.psg")), "tree.psg");
        Assert.Single(afterUndo.Roots);
    }
}
