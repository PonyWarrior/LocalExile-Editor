using System.Buffers.Binary;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class SafeguardsAndSanitizationTests : IDisposable
{
    private readonly string _workspaceDir;

    public SafeguardsAndSanitizationTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-safeguards-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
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
    // 1. Virtual Path & Input Sanitization
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("data/bad\0file.psg")]
    [InlineData("data/ctrl\x01name.txt")]
    [InlineData("data/bell\x07.txt")]
    [InlineData("data/line\nbreak.txt")]
    [InlineData("data/tab\tchar.txt")]
    [InlineData("../escape.txt")]
    [InlineData("a/../../escape.txt")]
    [InlineData("/absolute/path.txt")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("CON")]
    [InlineData("NUL")]
    [InlineData("PRN.txt")]
    [InlineData("AUX.psg")]
    [InlineData("COM1.txt")]
    [InlineData("data/com9.datc64")]
    [InlineData("metadata/LPT1.ao")]
    [InlineData("metadata/lpt9.tar.gz")]
    public void EditorWorkspace_NormalizeVirtualPath_RejectsUnsafeAndReservedPaths(string badPath)
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);

        EditorException ex = Assert.Throws<EditorException>(() => ws.NormalizeVirtualPath(badPath));
        Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, ex.ErrorCode);
    }

    [Fact]
    public void GraphService_RejectsNonFiniteCoordinates()
    {
        SeedValidPsgAndDat(_workspaceDir, includeDat: false);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        Assert.Throws<EditorException>(() =>
            assets.Graph.Edit("metadata/passiveskillgraph.psg", new GraphEditRequest("add_node", X: double.NaN, Y: 10.0)));

        Assert.Throws<EditorException>(() =>
            assets.Graph.Edit("metadata/passiveskillgraph.psg", new GraphEditRequest("add_node", X: 10.0, Y: double.PositiveInfinity)));

        Assert.Throws<EditorException>(() =>
            assets.Graph.Edit("metadata/passiveskillgraph.psg", new GraphEditRequest("move_node", NodeId: "20", X: double.NegativeInfinity, Y: 0.0)));
    }

    // -------------------------------------------------------------------------
    // 2. PSG Referential, Structural & Root-Delete Guards
    // -------------------------------------------------------------------------

    [Fact]
    public void PsgService_RejectsOrphanSkillIdMissingFromPassiveSkillsDat()
    {
        SeedValidPsgAndDat(_workspaceDir, includeDat: true);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // Node 9999 is not in Data/PassiveSkills.datc64 -> must be rejected with actionable error.
        AssetOperationResult<PsgInspectResult> res = assets.Psg.AddNode("metadata/passiveskillgraph.psg", nodeId: 9999, groupIndex: 0);

        Assert.False(res.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, res.ErrorCode);
        Assert.Contains(res.Diagnostics!, d => d.Code == "PSG_UNKNOWN_PASSIVE_SKILL" && d.Message.Contains("9999", StringComparison.Ordinal));
    }

    [Fact]
    public void PsgService_RejectsOutOfRangeDuplicateSelfLoopDanglingAndNonFiniteCoords()
    {
        SeedValidPsgAndDat(_workspaceDir, includeDat: false);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // Id == 0
        var zeroIdDoc = BuildPsgDoc(roots: [10u], groups:
        [
            new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(0u, 0u, 0u, [])]),
        ]);
        var resZero = assets.Psg.Save("metadata/passiveskillgraph.psg", zeroIdDoc);
        Assert.False(resZero.Ok);
        Assert.Contains(resZero.Diagnostics!, d => d.Code == "PSG_INVALID_NODE_ID");

        // Id > 65535
        var bigIdDoc = BuildPsgDoc(roots: [10u], groups:
        [
            new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(70000u, 0u, 0u, [])]),
        ]);
        var resBig = assets.Psg.Save("metadata/passiveskillgraph.psg", bigIdDoc);
        Assert.False(resBig.Ok);
        Assert.Contains(resBig.Diagnostics!, d => d.Code == "PSG_INVALID_NODE_ID");

        // Duplicate node IDs across groups
        var dupDoc = BuildPsgDoc(roots: [10u], groups:
        [
            new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(10u, 0u, 0u, [])]),
            new PassiveSkillGraphGroup(100f, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(10u, 0u, 0u, [])]),
        ]);
        var resDup = assets.Psg.Save("metadata/passiveskillgraph.psg", dupDoc);
        Assert.False(resDup.Ok);
        Assert.Contains(resDup.Diagnostics!, d => d.Code is "PSG004" or "PSG_DUP_NODE");

        // Self-loop edge
        var selfLoopDoc = BuildPsgDoc(roots: [10u], groups:
        [
            new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(10u, 0u, 0u, [10u])]),
        ]);
        var resSelf = assets.Psg.Save("metadata/passiveskillgraph.psg", selfLoopDoc);
        Assert.False(resSelf.Ok);
        Assert.Contains(resSelf.Diagnostics!, d => d.Code == "PSG_SELF_LOOP");

        // Dangling edge target
        var danglingDoc = BuildPsgDoc(roots: [10u], groups:
        [
            new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(10u, 0u, 0u, [404u])]),
        ]);
        var resDangling = assets.Psg.Save("metadata/passiveskillgraph.psg", danglingDoc);
        Assert.False(resDangling.Ok);
        Assert.Contains(resDangling.Diagnostics!, d => d.Code is "PSG006" or "PSG_DANGLING_EDGE");

        // Non-finite group coordinates
        var nanGroupDoc = BuildPsgDoc(roots: [10u], groups:
        [
            new PassiveSkillGraphGroup(float.NaN, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(10u, 0u, 0u, [])]),
        ]);
        var resNan = assets.Psg.Save("metadata/passiveskillgraph.psg", nanGroupDoc);
        Assert.False(resNan.Ok);
        Assert.Contains(resNan.Diagnostics!, d => d.Code == "PSG_NON_FINITE_COORD");
    }

    [Fact]
    public void PsgService_BlocksDeletingRootNode()
    {
        SeedValidPsgAndDat(_workspaceDir, includeDat: false);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        AssetOperationResult<PsgInspectResult> res = assets.Psg.Edit(
            "metadata/passiveskillgraph.psg",
            new PsgEditRequest("remove_node", NodeId: 10u));

        Assert.False(res.Ok);
        Assert.Equal("Cannot delete a passive tree root node.", res.ErrorMessage);
        Assert.Contains(res.Diagnostics!, d => d.Code == "PSG_DELETE_ROOT");

        // Non-root node 20 can still be deleted cleanly.
        AssetOperationResult<PsgInspectResult> okRes = assets.Psg.Edit(
            "metadata/passiveskillgraph.psg",
            new PsgEditRequest("remove_node", NodeId: 20u));
        Assert.True(okRes.Ok);
    }

    [Fact]
    public void DocumentSession_RoundTripGate_RefusesCorruptBytesAndNeverWritesToDisk()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        byte[] corruptDat = [0x01, 0x02, 0x03];
        AssetOperationResult<string> res = assets.Session.CommitSingleFile(
            "data/corrupt.datc64",
            corruptDat,
            "corrupt_write",
            new SemanticDiff("test", []),
            [],
            "ok",
            dryRun: false);

        Assert.False(res.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, res.ErrorCode);
        Assert.False(File.Exists(Path.Combine(_workspaceDir, "data", "corrupt.datc64")));
    }

    // -------------------------------------------------------------------------
    // 3. DAT64 Strict Cell & Type Validation
    // -------------------------------------------------------------------------

    [Fact]
    public void DataTableService_EditDatCell_RejectsInvalidTypesAndAcceptsValidValues()
    {
        SeedValidPsgAndDat(_workspaceDir, includeDat: true);
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // Out-of-range uint16 (PassiveSkillGraphId is U16)
        var outOfRangeU16 = assets.Data.EditDatCell("data/passiveskills.datc64", 0, "PassiveSkillGraphId", "70000");
        Assert.False(outOfRangeU16.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, outOfRangeU16.ErrorCode);

        // Non-numeric int (Stat1Value is I32)
        var nonNumericInt = assets.Data.EditDatCell("data/passiveskills.datc64", 0, "Stat1Value", "not_a_number");
        Assert.False(nonNumericInt.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, nonNumericInt.ErrorCode);

        // Invalid bool (IsNotable is Bool)
        var badBool = assets.Data.EditDatCell("data/passiveskills.datc64", 0, "IsNotable", "maybe");
        Assert.False(badBool.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, badBool.ErrorCode);

        // NaN & Infinity float validation via TryValidateDatCellValue
        var f32Col = new Dat64ColumnSchema
        {
            Index = 0,
            Name = "Scale",
            Type = Dat64ColumnType.F32,
            Offset = 0,
            Size = 4,
            ElementSize = 4,
        };
        Assert.False(DataTableService.TryValidateDatCellValue(f32Col, "NaN", null, out _, out string? nanErr));
        Assert.Contains("finite", nanErr!, StringComparison.OrdinalIgnoreCase);
        Assert.False(DataTableService.TryValidateDatCellValue(f32Col, "Infinity", null, out _, out _));
        Assert.True(DataTableService.TryValidateDatCellValue(f32Col, "1.5", null, out object? parsedF32, out _));
        Assert.Equal(1.5f, parsedF32);

        // Foreign-key row bounds validation
        var fkCol = new Dat64ColumnSchema
        {
            Index = 1,
            Name = "TargetKey",
            Type = Dat64ColumnType.ForeignRow,
            Offset = 0,
            Size = 16,
            ElementSize = 16,
            ReferenceTable = "Stats",
        };
        Assert.False(DataTableService.TryValidateDatCellValue(fkCol, "-5", targetTableRowCount: 10, out _, out _));
        Assert.False(DataTableService.TryValidateDatCellValue(fkCol, "10", targetTableRowCount: 10, out _, out _));
        Assert.True(DataTableService.TryValidateDatCellValue(fkCol, "-1", targetTableRowCount: 10, out object? nullFk, out _));
        Assert.Null(nullFk);
        Assert.True(DataTableService.TryValidateDatCellValue(fkCol, "9", targetTableRowCount: 10, out object? validFk, out _));
        Assert.Equal(9UL, validFk);

        // Valid cell edit persists and round-trips cleanly
        var okEdit = assets.Data.EditDatCell("data/passiveskills.datc64", 0, "Stat1Value", "42");
        Assert.True(okEdit.Ok);
        Assert.Equal("42", okEdit.Data?.AfterValue);
    }

    // -------------------------------------------------------------------------
    // 4. Atomic Writes & Snapshot-Before-Reset
    // -------------------------------------------------------------------------

    [Fact]
    public void EditorWorkspace_WriteAtomic_LeavesNoTempFilesAndIntactContent()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        byte[] payload = "atomic-write-payload-v1"u8.ToArray();

        ws.WriteAtomic("notes/test.txt", payload);

        string targetPath = Path.Combine(_workspaceDir, "notes", "test.txt");
        Assert.True(File.Exists(targetPath));
        Assert.Equal(payload, File.ReadAllBytes(targetPath));

        string[] leftoverTmp = Directory.GetFiles(Path.Combine(_workspaceDir, "notes"), "*.tmp.*");
        Assert.Empty(leftoverTmp);
    }

    // -------------------------------------------------------------------------
    // 5. WorkspacePreflightService + Pre-Restart Gate + 1-Click Revert
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WorkspacePreflight_CatchesBrokenPsgAndDat_BlocksRestart_AndRevertsCleanly()
    {
        SeedValidPsgAndDat(_workspaceDir, includeDat: true);

        // Plant a corrupt .datc64 override AND an orphan-node .psg override directly on disk.
        File.WriteAllBytes(Path.Combine(_workspaceDir, "data", "broken.datc64"), [0xDE, 0xAD, 0xBE, 0xEF]);
        var orphanPsg = BuildPsgDoc(roots: [10u], groups:
        [
            new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
            [
                new PassiveSkillGraphNode(10u, 0u, 0u, [8888u]),
                new PassiveSkillGraphNode(8888u, 1u, 0u, []), // missing from PassiveSkills.datc64
            ]),
        ]);
        File.WriteAllBytes(
            Path.Combine(_workspaceDir, "metadata", "passiveskillgraph.psg"),
            PassiveSkillGraphCodec.Instance.Write(orphanPsg));

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        // Preflight catches both broken files
        PreflightReport report = assets.Preflight.ValidateWorkspace();
        Assert.False(report.Ok);
        Assert.Contains(report.BrokenVirtualPaths, p => p.Equals("data/broken.datc64", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.BrokenVirtualPaths, p => p.Equals("metadata/passiveskillgraph.psg", StringComparison.OrdinalIgnoreCase));

        // Wire into MainWindowViewModel with stub client & server restart runners
        var clientRunner = new StubClientRunner();
        var serverRunner = new StubServerRunner();
        using var vm = new MainWindowViewModel(
            assets,
            new LiveMcpOptions(SearchDirectory: _workspaceDir, AllowWrites: true),
            clientRestartConfig: new ClientRestartConfig("poe.exe", _workspaceDir),
            clientProcessRunner: clientRunner,
            serverRestartConfig: new ServerRestartConfig("server.ps1", _workspaceDir),
            serverRestartRunner: serverRunner);

        // Both RestartClientCommand and RestartServerCommand MUST be blocked by preflight!
        vm.RestartClientCommand.Execute(null);
        await Task.Delay(50);
        Assert.Equal(0, clientRunner.LaunchCount);
        Assert.True(vm.HasPreflightErrors);
        Assert.Contains("blocked by preflight", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        vm.RestartServerCommand.Execute(null);
        await Task.Delay(50);
        Assert.Equal(0, serverRunner.RunCount);

        // 1-click Revert Broken Files snapshots and removes broken overrides, leaving workspace clean
        Assert.True(vm.RevertBrokenFilesCommand.CanExecute(null));
        vm.RevertBrokenFilesCommand.Execute(null);

        Assert.False(vm.HasPreflightErrors);
        PreflightReport afterRevert = assets.Preflight.ValidateWorkspace();
        Assert.True(afterRevert.Ok);
        Assert.NotEmpty(assets.Revisions.ListRevisions("data/broken.datc64"));
        Assert.NotEmpty(assets.Revisions.ListRevisions("metadata/passiveskillgraph.psg"));
    }

    // -------------------------------------------------------------------------
    // 6. ServerPassiveSyncService Transactional Rollback & Quick Check
    // -------------------------------------------------------------------------

    [Fact]
    public void ServerPassiveSyncService_RollsBackTransactionOnError_AndPassesQuickCheck()
    {
        string dbPath = Path.Combine(_workspaceDir, "client.db");
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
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
                    "Stat5Value" INTEGER
                );
                INSERT INTO "PassiveSkills" ("_row", "Id", "PassiveSkillGraphId", "Name", "Stats", "Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value")
                VALUES
                    (0, 'life_a', 10, 'Original Life A', '[]', 5, 0, 0, 0, 0),
                    (1, 'life_b', 10, 'Original Life B', '[]', 5, 0, 0, 0, 0);
                CREATE TRIGGER abort_second_row BEFORE UPDATE ON "PassiveSkills"
                WHEN OLD."_row" = 1
                BEGIN
                    SELECT RAISE(ABORT, 'simulated mid-transaction failure');
                END;
                """;
            cmd.ExecuteNonQuery();
        }

        var sync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        Assert.True(sync.CheckIntegrity(out _));

        var effect = new PassiveSkillEffectInfo(
            RowIndex: 0,
            PassiveSkillGraphId: 10,
            Id: "life_a",
            Name: "Corrupted Partial Update",
            Role: "Small",
            Stats: [],
            MaxStatSlots: 5);

        ServerPassiveSyncResult res = sync.SyncPassiveSkillEffect(effect);
        Assert.False(res.Synced);
        Assert.Contains("simulated mid-transaction failure", res.Message, StringComparison.OrdinalIgnoreCase);

        // Verify rollback: row 0 MUST still have 'Original Life A', NOT 'Corrupted Partial Update'.
        using (var verifyConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            verifyConn.Open();
            using SqliteCommand q = verifyConn.CreateCommand();
            q.CommandText = "SELECT \"Name\" FROM \"PassiveSkills\" WHERE \"_row\" = 0;";
            Assert.Equal("Original Life A", q.ExecuteScalar() as string);
        }

        Assert.True(ServerPassiveSyncService.QuickCheckDatabase(dbPath, out _));
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static PassiveSkillGraphDocument BuildPsgDoc(
        IReadOnlyList<uint> roots,
        IReadOnlyList<PassiveSkillGraphGroup> groups)
        => new(Version: 3, Kind: 0, Orbits: [1, 6, 12, 12, 40], Roots: roots, Groups: groups);

    private static void SeedValidPsgAndDat(string dir, bool includeDat)
    {
        var psgDoc = BuildPsgDoc(
            roots: [10u],
            groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(10u, 0u, 0u, [20u]),
                    new PassiveSkillGraphNode(20u, 1u, 2u, []),
                ]),
            ]);

        string psgPath = Path.Combine(dir, "metadata", "passiveskillgraph.psg");
        Directory.CreateDirectory(Path.GetDirectoryName(psgPath)!);
        File.WriteAllBytes(psgPath, PassiveSkillGraphCodec.Instance.Write(psgDoc));

        if (includeDat)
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

            foreach ((ushort gid, string id, string name) in new (ushort, string, string)[]
            {
                (10, "root_node", "Start"),
                (20, "small_life", "Life"),
            })
            {
                byte[] row = patcher.CreateBlankRow(schema);
                patcher.SetStringFresh(row, idCol.Offset, id);
                patcher.SetStringFresh(row, nameCol.Offset, name);
                Dat64TablePatcher.WriteUInt16(row, gidCol.Offset, gid);
                Dat64TablePatcher.WriteBool(row, notableCol.Offset, false);
                patcher.AppendRow(row);
            }

            string datPath = Path.Combine(dir, "data", "passiveskills.datc64");
            Directory.CreateDirectory(Path.GetDirectoryName(datPath)!);
            File.WriteAllBytes(datPath, patcher.BuildAndVerify().Serialize());
        }
    }

    private sealed class StubClientRunner : IClientProcessRunner
    {
        public int LaunchCount { get; private set; }
        public bool FileExists(string path) => true;
        public string? TryGetProcessExecutablePath(int pid) => null;
        public bool TryStopProcess(int pid, int gracefulTimeoutMs = 3000, int killTimeoutMs = 5000) => true;
        public int StartProcess(
            string exePath,
            string? workingDirectory,
            string? arguments,
            IReadOnlyDictionary<string, string> environmentVariables)
        {
            LaunchCount++;
            return 1234;
        }
    }

    private sealed class StubServerRunner : IServerRestartRunner
    {
        public int RunCount { get; private set; }
        public bool FileExists(string path) => true;
        public Task<ServerRestartRunResult> RunRestartScriptAsync(
            string scriptPath,
            string? workingDirectory,
            CancellationToken ct = default)
        {
            RunCount++;
            return Task.FromResult(new ServerRestartRunResult(0, "ok"));
        }

        public Task<bool> IsLoopbackPortListeningAsync(int port, CancellationToken ct = default) =>
            Task.FromResult(true);
    }
}
