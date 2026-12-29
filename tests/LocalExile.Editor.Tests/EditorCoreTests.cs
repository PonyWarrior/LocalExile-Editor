using System.Buffers.Binary;
using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Objects;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Client.AssetPipeline.UI;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class EditorCoreTests : IDisposable
{
    private readonly string _tempDir;

    public EditorCoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "le-editor-core-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore cleanup lock */ }
        }
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("bad\0name.txt")]
    public void Workspace_RejectsPathTraversalAndAbsolutePaths(string badPath)
    {
        using var ws = new EditorWorkspace(_tempDir, allowWrites: true);
        var ex = Assert.Throws<EditorException>(() => ws.NormalizeVirtualPath(badPath));
        Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, ex.ErrorCode);
    }

    [Fact]
    public void Workspace_ReadOnlyRejectsWrites_AndAtomicWriteCreatesBak()
    {
        using (var ro = new EditorWorkspace(_tempDir, allowWrites: false))
        {
            var ex = Assert.Throws<EditorException>(() => ro.WriteAtomic("test.txt", "hello"u8.ToArray()));
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, ex.ErrorCode);
        }

        using var rw = new EditorWorkspace(_tempDir, allowWrites: true);
        rw.WriteAtomic("sub/test.txt", "v1"u8.ToArray());
        rw.WriteAtomic("sub/test.txt", "v2"u8.ToArray());

        string full = Path.Combine(_tempDir, "sub", "test.txt");
        Assert.Equal("v2", File.ReadAllText(full));
        Assert.Equal("v1", File.ReadAllText(full + ".bak"));
    }

    [Fact]
    public void Psg_EditValidateUndoRedo_LosslessRoundTrip()
    {
        byte[] initialPsg = BuildSamplePsg();
        File.WriteAllBytes(Path.Combine(_tempDir, "tree.psg"), initialPsg);

        using var ws = new EditorWorkspace(_tempDir, allowWrites: true);
        using var svc = new AssetService(ws);

        PsgInspectResult inspect = svc.Psg.Inspect("tree.psg");
        Assert.Equal((byte)3, inspect.Version);
        Assert.Equal(2, inspect.TotalNodes);
        Assert.Empty(inspect.Diagnostics);

        // Add node 300 in group 0
        var addRes = svc.Psg.Edit("tree.psg", new PsgEditRequest("add_node", NodeId: 300, GroupIndex: 0, Orbit: 1, OrbitIndex: 2));
        Assert.True(addRes.Ok);
        Assert.Equal(3, addRes.Data!.TotalNodes);

        // Connect 100 -> 300
        var connRes = svc.Psg.Edit("tree.psg", new PsgEditRequest("connect", NodeId: 100, TargetNodeId: 300));
        Assert.True(connRes.Ok);

        // Connecting to non-existent node 9999 fails PSG006 validation and does NOT mutate
        var badConn = svc.Psg.Edit("tree.psg", new PsgEditRequest("connect", NodeId: 100, TargetNodeId: 9999));
        Assert.False(badConn.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, badConn.ErrorCode);
        Assert.Contains(badConn.Diagnostics!, d => d.Code == "PSG006");

        // Undo both commits -> exact byte match with initial PSG
        Assert.True(svc.Undo().Ok);
        Assert.True(svc.Undo().Ok);
        Assert.Equal(initialPsg, File.ReadAllBytes(Path.Combine(_tempDir, "tree.psg")));

        // Redo restores node 300
        Assert.True(svc.Redo().Ok);
        Assert.Equal(3, svc.Psg.Inspect("tree.psg").TotalNodes);
    }

    [Fact]
    public void ObjAndGeal_InheritanceAndSurgicalEdit_PreservesUtf16LeBomCrlf()
    {
        string baseOt = "version 2\nabstract\nBase\n{\n\tlife = 100\n}\n";
        string childOt = "version 2\nextends \"Metadata/Base\"\nBase\n{\n\tname = \"Goblin\"\n\ton_death = {\n\t\tlocal x = 1;\n\t}\n}\n";
        Directory.CreateDirectory(Path.Combine(_tempDir, "Metadata"));
        File.WriteAllBytes(Path.Combine(_tempDir, "Metadata", "Base.ot"), AssetTextEncoding.EncodeUtf16LeCrlf(baseOt, includeBom: true));
        File.WriteAllBytes(Path.Combine(_tempDir, "Metadata", "Goblin.ot"), AssetTextEncoding.EncodeUtf16LeCrlf(childOt, includeBom: true));

        using var ws = new EditorWorkspace(_tempDir, allowWrites: true);
        using var svc = new AssetService(ws);

        ObjInspectResult resolved = svc.Obj.Inspect("Metadata/Goblin.ot", resolveInheritance: true);
        Assert.True(resolved.InheritanceResolved);
        var baseSection = Assert.Single(resolved.Entries, e => e.Kind == "section" && e.Name == "Base");
        Assert.Contains(baseSection.Entries!, e => e.Key == "life" && e.Value == "100");
        Assert.Contains(baseSection.Entries!, e => e.Key == "name" && e.Value == "\"Goblin\"");

        var editRes = svc.Obj.Edit("Metadata/Goblin.ot", new ObjEditRequest("set_key", Section: "Base", Key: "speed", Value: "42"));
        Assert.True(editRes.Ok);

        byte[] written = File.ReadAllBytes(Path.Combine(_tempDir, "Metadata", "Goblin.ot"));
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(written, expectBom: true));

        // Malformed GEAL script rejected
        var badGeal = svc.Obj.Edit("Metadata/Goblin.ot", new ObjEditRequest("set_script", Section: "Base", Key: "on_death", ScriptSource: "if (x == ) {"));
        Assert.False(badGeal.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, badGeal.ErrorCode);
    }

    [Fact]
    public void Ui_EditAndValidation_RejectsInvalidRgbaAndPreservesEncoding()
    {
        string uiText = "<LAYOUT>\nbegin Standard::Frame\n\tid = \"MainFrame\";\n\twidth = 300;\nend\n";
        File.WriteAllBytes(Path.Combine(_tempDir, "panel.ui"), AssetTextEncoding.EncodeUtf16LeCrlf(uiText, includeBom: true));

        using var ws = new EditorWorkspace(_tempDir, allowWrites: true);
        using var svc = new AssetService(ws);

        var okEdit = svc.Ui.Edit("panel.ui", new UiEditRequest("set_property", ControlId: "MainFrame", Key: "height", Value: "200"));
        Assert.True(okEdit.Ok);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(File.ReadAllBytes(Path.Combine(_tempDir, "panel.ui")), expectBom: true));

        // rgba() violates UI005
        var badColor = svc.Ui.Edit("panel.ui", new UiEditRequest("set_property", ControlId: "MainFrame", Key: "background_colour", Value: "rgba(255, 0, 0, 128)"));
        Assert.False(badColor.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, badColor.ErrorCode);
        Assert.Contains(badColor.Diagnostics!, d => d.Code == "UI005");
    }

    [Fact]
    public void Terrain_EnvDgrTsiTgt_EditAndEncodingContracts()
    {
        File.WriteAllBytes(Path.Combine(_tempDir, "area.env"), AssetTextEncoding.EncodeUtf16LeCrlf("{\"ambient\": {\"intensity\": 1.0}}\n", includeBom: true));
        string dgrText = "version 19\nSize: 4 4\nNodes: 2\nEdges: 1\n0 0 1 0 \"start\"\n1 1 0 \"end\"\n0 1 0 0\n";
        File.WriteAllBytes(Path.Combine(_tempDir, "area.dgr"), AssetTextEncoding.EncodeUtf16LeCrlf(dgrText, includeBom: true));
        File.WriteAllBytes(Path.Combine(_tempDir, "area.tsi"), AssetTextEncoding.EncodeUtf16LeCrlf("version 1\nTileSet \"Tiles/Default\"\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(_tempDir, "tile.tgt"), AssetTextEncoding.EncodeUtf16LeCrlf("version 3\nTileMesh \"Art/tile.sm\"\n", includeBom: false));

        using var ws = new EditorWorkspace(_tempDir, allowWrites: true);
        using var svc = new AssetService(ws);

        var envEdit = svc.Terrain.Edit("area.env", new TerrainEditRequest("set_json_path", JsonPath: "ambient.intensity", StringValue: "2.5"));
        Assert.True(envEdit.Ok);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(File.ReadAllBytes(Path.Combine(_tempDir, "area.env")), expectBom: true));

        var dgrEdit = svc.Terrain.Edit("area.dgr", new TerrainEditRequest("move_node", NodeIndex: 1, X: 3, Y: 2));
        Assert.True(dgrEdit.Ok);

        var tsiEdit = svc.Terrain.Edit("area.tsi", new TerrainEditRequest("set_entry", Key: "RoomSet", StringValue: "\"Rooms/Main\""));
        Assert.True(tsiEdit.Ok);

        var tgtEdit = svc.Terrain.Edit("tile.tgt", new TerrainEditRequest("append_line", StringValue: "GroundMaterials 0"));
        Assert.True(tgtEdit.Ok);
        // .tgt must NOT have UTF-16LE BOM!
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(File.ReadAllBytes(Path.Combine(_tempDir, "tile.tgt")), expectBom: false));
    }

    [Fact]
    public void SqliteAndDat64_InspectQueryAndSafetyDenylist()
    {
        // Create minimal SQLite DB
        string dbPath = Path.Combine(_tempDir, "world.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE areas (id TEXT PRIMARY KEY, level INTEGER); INSERT INTO areas VALUES ('act1_town', 1), ('act1_coast', 2);";
            cmd.ExecuteNonQuery();
        }

        // Create minimal binary .datc64 (2 rows, stride 4 bytes + 8-byte sentinel)
        byte[] datBytes = new byte[4 + 8 + 8];
        BinaryPrimitives.WriteUInt32LittleEndian(datBytes.AsSpan(0, 4), 2u);
        BinaryPrimitives.WriteInt32LittleEndian(datBytes.AsSpan(4, 4), 10);
        BinaryPrimitives.WriteInt32LittleEndian(datBytes.AsSpan(8, 4), 20);
        BinaryPrimitives.WriteUInt64LittleEndian(datBytes.AsSpan(12, 8), Dat64Table.Sentinel);
        File.WriteAllBytes(Path.Combine(_tempDir, "CustomTable.datc64"), datBytes);

        // Create mod.json
        File.WriteAllText(Path.Combine(_tempDir, "mod.json"), "{\"id\":\"test-mod\",\"version\":\"1.0.0\"}");

        using var ws = new EditorWorkspace(_tempDir, allowWrites: true);
        using var svc = new AssetService(ws);

        SqliteSchemaResult schema = svc.Data.GetSqliteSchema("world.db");
        var tbl = Assert.Single(schema.Tables);
        Assert.Equal("areas", tbl.Name);
        Assert.Equal(2, tbl.RowCount);

        SqliteQueryResult query = svc.Data.QuerySqlite("world.db", "SELECT id, level FROM areas ORDER BY level");
        Assert.Equal(2, query.Rows.Count);
        Assert.Equal("act1_town", query.Rows[0][0]);

        // Mutating/unsafe SQL rejected in sqlite_query
        var ex = Assert.Throws<EditorException>(() => svc.Data.QuerySqlite("world.db", "DROP TABLE areas"));
        Assert.Equal(EditorErrorCodes.SqlUnsafe, ex.ErrorCode);

        // StageSqlite dryRun rolls back
        var dryStage = svc.Data.StageSqlite("world.db", "INSERT INTO areas VALUES ('act1_mud', 3);", dryRun: true);
        Assert.True(dryStage.Ok);
        Assert.Equal(2, svc.Data.QuerySqlite("world.db", "SELECT id FROM areas").Rows.Count);

        // StageSqlite denylist rejects ATTACH
        var unsafeStage = svc.Data.StageSqlite("world.db", "ATTACH DATABASE 'other.db' AS x;", dryRun: true);
        Assert.False(unsafeStage.Ok);
        Assert.Equal(EditorErrorCodes.SqlUnsafe, unsafeStage.ErrorCode);

        // Dat64 inspect
        DatInspectResult dat = svc.Data.InspectDat("CustomTable.datc64");
        Assert.Equal(2, dat.RowCount);
        Assert.Equal(4, dat.RowStride);

        // mod.json validate
        AssetValidateResult modVal = svc.ValidateAsset("mod.json");
        Assert.True(modVal.Valid);
    }

    internal static byte[] BuildSamplePsg()
    {
        var doc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12],
            Roots: [100],
            Groups:
            [
                new PassiveSkillGraphGroup(10f, 20f, 0, 0, 0,
                [
                    new PassiveSkillGraphNode(100, 0, 0, [200]),
                    new PassiveSkillGraphNode(200, 1, 0, []),
                ]),
            ]);
        return PassiveSkillGraphCodec.Instance.Write(doc);
    }
}
