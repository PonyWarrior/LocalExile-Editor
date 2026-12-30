using System.Buffers.Binary;
using System.Text.Json;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class ServerPassiveGraphSyncTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _workspaceDir;

    public ServerPassiveGraphSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "le-editor-graph-sync-tests-" + Guid.NewGuid().ToString("N"));
        _workspaceDir = Path.Combine(_tempDir, "workspace");
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void SyncGraphToServerDb_NormalGraph_AddsNode65529_UndirectedLinks_Groups_PassiveRow_AndRestoresStock()
    {
        string dbPath = Path.Combine(_tempDir, "client.db");
        CreateRealSchemaClientDb(dbPath);

        var sync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        Assert.False(sync.HasGraphBackups);
        Assert.False(sync.HasGraphBackup("Metadata/PassiveSkillGraph.psg"));

        // Add custom node 65529 in a new group at (1200, -450), connected unidirectionally in PSG from 65529 -> 50459.
        var editedDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16, 16, 40, 72, 72],
            Roots: [50459u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(50459u, 0u, 0u, [100u]),
                    new PassiveSkillGraphNode(100u, 1u, 2u, []),
                ]),
                new PassiveSkillGraphGroup(1200f, -450f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(65529u, 2u, 4u, [50459u]),
                ]),
            ]);

        var customEffect = new PassiveSkillEffectInfo(
            RowIndex: 99,
            PassiveSkillGraphId: 65529,
            Id: "custom_passive_65529",
            Name: "Custom Test Node",
            Role: "Notable",
            Stats: [new PassiveStatValue("base_maximum_life", StatRowIndex: 0, Value: 50)],
            MaxStatSlots: 5);

        ServerPassiveGraphSyncResult res = sync.SyncGraphToServerDb(
            "Metadata/PassiveSkillGraph.psg",
            editedDoc,
            passiveLookup: id => id == 65529u ? customEffect : null);

        Assert.True(res.Attempted);
        Assert.True(res.Synced);
        Assert.Equal("normal", res.GraphName);
        Assert.Equal(3, res.NodesWritten);
        Assert.Equal(2, res.GroupsWritten);
        Assert.True(sync.HasGraphBackups);
        Assert.True(sync.HasGraphBackup("Metadata/PassiveSkillGraph.psg"));
        Assert.True(sync.CheckIntegrity(out _));

        // 1. Verify undirected links in passive_graph_nodes for normal (graph = 0)
        Dictionary<int, int[]> normalLinks = ReadGraphNodes(dbPath, graphIndex: 0);
        Assert.Equal(3, normalLinks.Count);
        Assert.Contains(50459, normalLinks[65529]);
        Assert.Contains(65529, normalLinks[50459]);
        Assert.Contains(100, normalLinks[50459]);
        Assert.Contains(50459, normalLinks[100]);

        // 2. Verify passive_graph_groups + passive_graph_group_nodes for normal (graph = 0)
        List<(double X, double Y, List<(int Id, int Orbit, int OrbitIndex)> Members)> normalGroups = ReadGraphGroups(dbPath, graphIndex: 0);
        Assert.Equal(2, normalGroups.Count);
        Assert.Equal(1200.0, normalGroups[1].X, precision: 2);
        Assert.Equal(-450.0, normalGroups[1].Y, precision: 2);
        Assert.Single(normalGroups[1].Members);
        Assert.Equal((65529, 2, 4), normalGroups[1].Members[0]);

        // 3. Verify sibling graphs (phrecia=1, atlas=2) kept exact intact nodes & dense grp FK indices!
        Dictionary<int, int[]> atlasLinks = ReadGraphNodes(dbPath, graphIndex: 2);
        Assert.Equal(2, atlasLinks.Count);
        Assert.Contains(29046, atlasLinks[29045]);
        List<(double X, double Y, List<(int Id, int Orbit, int OrbitIndex)> Members)> atlasGroups = ReadGraphGroups(dbPath, graphIndex: 2);
        Assert.Single(atlasGroups);
        Assert.Equal(2, atlasGroups[0].Members.Count);
        Assert.Equal(29045, atlasGroups[0].Members[0].Id);
        Assert.Equal(29046, atlasGroups[0].Members[1].Id);

        // 4. Verify PassiveSkills row for 65529 was inserted with valid ordinary columns
        AssertPassiveRowIsValidOrdinary(dbPath, 65529, "Custom Test Node", expectedNotable: true);

        // 5. Disconnecting & removing node 65529 and re-syncing cleans it out
        var removedDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16, 16, 40, 72, 72],
            Roots: [50459u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(50459u, 0u, 0u, [100u]),
                    new PassiveSkillGraphNode(100u, 1u, 2u, []),
                ]),
            ]);
        ServerPassiveGraphSyncResult removeRes = sync.SyncGraphToServerDb("Metadata/PassiveSkillGraph.psg", removedDoc);
        Assert.True(removeRes.Synced);
        Dictionary<int, int[]> afterRemove = ReadGraphNodes(dbPath, graphIndex: 0);
        Assert.Equal(2, afterRemove.Count);
        Assert.False(afterRemove.ContainsKey(65529));
        Assert.DoesNotContain(65529, afterRemove[50459]);

        // 6. RestoreStockGraph restores exact stock rows (even from a fresh service instance)
        var freshSync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        Assert.True(freshSync.HasGraphBackup("Metadata/PassiveSkillGraph.psg"));

        ServerPassiveResetResult restoreRes = freshSync.RestoreStockGraph("Metadata/PassiveSkillGraph.psg");
        Assert.True(restoreRes.Restored);
        Assert.Equal(2, restoreRes.RowsRestored);
        Assert.False(freshSync.HasGraphBackup("Metadata/PassiveSkillGraph.psg"));

        Dictionary<int, int[]> restoredLinks = ReadGraphNodes(dbPath, graphIndex: 0);
        Assert.Equal(2, restoredLinks.Count);
        Assert.Equal([100], restoredLinks[50459]);
        Assert.Equal([50459], restoredLinks[100]);
        Assert.Equal("STOCK_NORMAL_SHA", ReadGraphSha(dbPath, "normal"));
        Assert.True(freshSync.CheckIntegrity(out _));
    }

    [Fact]
    public void SyncGraphToServerDb_AtlasGraph_SyncsAtlasTables_AndPreservesNormalGraph()
    {
        string dbPath = Path.Combine(_tempDir, "atlas-client.db");
        CreateRealSchemaClientDb(dbPath);

        var sync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        var atlasDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16, 16, 40, 72, 72],
            Roots: [29045u],
            Groups:
            [
                new PassiveSkillGraphGroup(10f, 20f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(29045u, 0u, 0u, [29046u]),
                    new PassiveSkillGraphNode(29046u, 1u, 0u, []),
                ]),
                new PassiveSkillGraphGroup(300f, 400f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(65530u, 0u, 0u, [29046u]),
                ]),
            ]);

        var atlasEffect = new PassiveSkillEffectInfo(
            RowIndex: 100,
            PassiveSkillGraphId: 65530,
            Id: string.Empty,
            Name: "Custom Atlas Node",
            Role: "Small",
            Stats: [],
            MaxStatSlots: 5);

        // Test alias path Metadata/AtlasPassiveSkillGraph.psg -> 'atlas'
        ServerPassiveGraphSyncResult res = sync.SyncGraphToServerDb(
            "Metadata/AtlasPassiveSkillGraph.psg",
            atlasDoc,
            passiveLookup: id => id == 65530u ? atlasEffect : null);

        Assert.True(res.Synced);
        Assert.Equal("atlas", res.GraphName);
        Assert.Equal(3, res.NodesWritten);
        Assert.Equal(2, res.GroupsWritten);

        Dictionary<int, int[]> atlasLinks = ReadGraphNodes(dbPath, graphIndex: 2);
        Assert.Contains(29046, atlasLinks[65530]);
        Assert.Contains(65530, atlasLinks[29046]);

        // Normal graph (graph = 0) untouched
        Dictionary<int, int[]> normalLinks = ReadGraphNodes(dbPath, graphIndex: 0);
        Assert.Equal(2, normalLinks.Count);
        Assert.Equal([100], normalLinks[50459]);

        // Atlas PassiveSkills row gets atlas_ prefix so AtlasPassives.LoadNodes picks it up
        Assert.StartsWith("atlas_", ReadPassiveId(dbPath, 65530), StringComparison.Ordinal);

        // Reset restores stock atlas graph
        ServerPassiveResetResult restoreRes = sync.RestoreStockGraph("Metadata/AtlasSkillGraphs/AtlasSkillGraph.psg");
        Assert.True(restoreRes.Restored);
        Dictionary<int, int[]> restoredAtlas = ReadGraphNodes(dbPath, graphIndex: 2);
        Assert.Equal(2, restoredAtlas.Count);
        Assert.False(restoredAtlas.ContainsKey(65530));
        Assert.Equal("STOCK_ATLAS_SHA", ReadGraphSha(dbPath, "atlas"));
    }

    [Fact]
    public void GraphViewModel_SaveAndResetPsg_SyncsAndRestoresServerClientDbGraphTables()
    {
        const string psgPath = "metadata/passiveskillgraph.psg";
        string dbPath = Path.Combine(_tempDir, "vm-client.db");
        CreateRealSchemaClientDb(dbPath);

        byte[] statsBytes = BuildStatsDatBytes(["base_maximum_life"]);
        byte[] passivesBytes = BuildPassiveSkillsDatBytes(
        [
            (50459, "witch_start", "Witch", [(0, 10)]),
            (100, "small_life_1", "Life", [(0, 12)]),
        ]);
        byte[] psgBytes = PassiveSkillGraphCodec.Instance.Write(new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 16, 16, 40, 72, 72],
            Roots: [50459u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(50459u, 0u, 0u, [100u]),
                    new PassiveSkillGraphNode(100u, 1u, 2u, []),
                ]),
            ]));

        using var archive = new InMemoryArchive
        {
            [psgPath] = psgBytes,
            [DataTableService.StatsDatPath] = statsBytes,
            [DataTableService.PassiveSkillsDatPath] = passivesBytes,
        };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        var serverSync = new ServerPassiveSyncService(dbPath, _workspaceDir);
        var vm = new GraphViewModel(assets, static () => { }, serverPassiveSync: serverSync);

        vm.LoadGraphByPath(psgPath);
        string? addedId = vm.AddNodeAt(800.0, 250.0, nodeIdOverride: "65529");
        Assert.Equal("65529", addedId);

        vm.ConnectNodes("65529", "100");
        vm.SaveToWorkspace();

        Assert.Contains("synced passive graph", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Restart Server", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        Dictionary<int, int[]> syncedNodes = ReadGraphNodes(dbPath, graphIndex: 0);
        Assert.True(syncedNodes.ContainsKey(65529));
        Assert.Contains(100, syncedNodes[65529]);
        Assert.Contains(65529, syncedNodes[100]);

        // Reset to Default restores .psg, PassiveSkills.datc64, and server client.db graph tables + PassiveSkills
        vm.ResetToDefaultCommand.Execute(null);

        Dictionary<int, int[]> restoredNodes = ReadGraphNodes(dbPath, graphIndex: 0);
        Assert.Equal(2, restoredNodes.Count);
        Assert.False(restoredNodes.ContainsKey(65529));
        Assert.DoesNotContain(65529, restoredNodes[100]);
        Assert.False(serverSync.HasGraphBackups);
        Assert.False(serverSync.HasPassiveRowBackups);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static void CreateRealSchemaClientDb(string dbPath)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE "Stats" (
                "_row" INTEGER PRIMARY KEY,
                "Id" TEXT
            );
            INSERT INTO "Stats" ("_row", "Id") VALUES (0, 'base_maximum_life');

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
                "Name" TEXT,
                "Characters" JSON,
                "IsKeystone" BOOLEAN,
                "IsNotable" BOOLEAN,
                "IsJustIcon" BOOLEAN,
                "IsJewelSocket" BOOLEAN,
                "AscendancyKey" INTEGER,
                "IsAscendancyStartingNode" BOOLEAN,
                "SkillPointsGranted" INTEGER,
                "IsMultipleChoice" BOOLEAN,
                "IsMultipleChoiceOption" BOOLEAN,
                "IsAnointmentOnly" BOOLEAN,
                "__col26" INTEGER,
                "IsExpansion" BOOLEAN,
                "IsProxyPassive" BOOLEAN,
                "MasteryGroup" INTEGER,
                "HasHardmodeAlternate" BOOLEAN,
                "DescendancyKey" INTEGER
            );
            INSERT INTO "PassiveSkills"
                ("_row", "Id", "Stats", "Stat1Value", "Stat2Value", "Stat3Value", "Stat4Value", "Stat5Value",
                 "PassiveSkillGraphId", "Name", "Characters", "IsKeystone", "IsNotable", "IsJustIcon", "IsJewelSocket",
                 "AscendancyKey", "IsAscendancyStartingNode", "SkillPointsGranted", "IsMultipleChoice", "IsMultipleChoiceOption",
                 "IsAnointmentOnly", "__col26", "IsExpansion", "IsProxyPassive", "MasteryGroup", "HasHardmodeAlternate", "DescendancyKey")
            VALUES
                (0, 'witch_start', '[]', 0, 0, 0, 0, 0, 50459, 'Witch', '[3]', 0, 0, 0, 0, NULL, 0, 0, 0, 0, 0, 0, 0, 0, NULL, 0, NULL),
                (1, 'small_life_1', '[0]', 12, 0, 0, 0, 0, 100, 'Life', '[]', 0, 0, 0, 0, NULL, 0, 0, 0, 0, 0, 0, 0, 0, NULL, 0, NULL),
                (2, 'atlas_start', '[]', 0, 0, 0, 0, 0, 29045, 'Atlas Start', '[]', 0, 0, 0, 0, NULL, 0, 0, 0, 0, 0, 0, 0, 0, NULL, 0, NULL);

            CREATE TABLE "passive_graphs" (
                "_row" INTEGER PRIMARY KEY,
                "graph" TEXT,
                "source" TEXT,
                "sha256" TEXT,
                "roots" JSON,
                "orbits" JSON
            );
            INSERT INTO "passive_graphs" VALUES
                (0, 'normal', 'metadata/passiveskillgraph.psg', 'STOCK_NORMAL_SHA', '[50459]', '[1,6,16,16,40,72,72]'),
                (1, 'phrecia', 'derived: phrecia', 'STOCK_PHRECIA_SHA', '[50459]', '[1,6,16,16,40,72,72]'),
                (2, 'atlas', 'metadata/atlasskillgraphs/atlasskillgraph.psg', 'STOCK_ATLAS_SHA', '[29045]', '[1,6,16,16,40,72,72]');

            CREATE TABLE "passive_graph_nodes" (
                "_row" INTEGER PRIMARY KEY,
                "graph" INTEGER,
                "ord" INTEGER,
                "id" INTEGER,
                "adjacent" JSON
            );
            INSERT INTO "passive_graph_nodes" VALUES
                (0, 0, 0, 100, '[50459]'),
                (1, 0, 1, 50459, '[100]'),
                (2, 1, 0, 50459, '[]'),
                (3, 2, 0, 29045, '[29046]'),
                (4, 2, 1, 29046, '[29045]');

            CREATE TABLE "passive_graph_groups" (
                "_row" INTEGER PRIMARY KEY,
                "graph" INTEGER,
                "ord" INTEGER,
                "x" REAL,
                "y" REAL
            );
            INSERT INTO "passive_graph_groups" VALUES
                (0, 0, 0, 0.0, 0.0),
                (1, 1, 0, 5.0, 5.0),
                (2, 2, 0, 10.0, 20.0);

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
                (1, 0, 1, 100, 1, 2),
                (2, 1, 0, 50459, 0, 0),
                (3, 2, 0, 29045, 0, 0),
                (4, 2, 1, 29046, 1, 0);
            """;
        cmd.ExecuteNonQuery();
    }

    private static Dictionary<int, int[]> ReadGraphNodes(string dbPath, int graphIndex)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        var result = new Dictionary<int, int[]>();
        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT \"id\", \"adjacent\" FROM \"passive_graph_nodes\" WHERE \"graph\" = $g ORDER BY \"_row\";";
        cmd.Parameters.AddWithValue("$g", graphIndex);
        using SqliteDataReader r = cmd.ExecuteReader();
        while (r.Read())
        {
            int id = r.GetInt32(0);
            int[] adj = JsonSerializer.Deserialize<int[]>(r.GetString(1)) ?? [];
            result[id] = adj;
        }

        return result;
    }

    private static List<(double X, double Y, List<(int Id, int Orbit, int OrbitIndex)> Members)> ReadGraphGroups(string dbPath, int graphIndex)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        var allGroups = new List<(int Graph, double X, double Y, List<(int Id, int Orbit, int OrbitIndex)> Members)>();
        using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT \"graph\", \"x\", \"y\" FROM \"passive_graph_groups\" ORDER BY \"_row\";";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                allGroups.Add((r.GetInt32(0), r.GetDouble(1), r.GetDouble(2), []));
            }
        }

        using (SqliteCommand cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT \"grp\", \"id\", \"orbit\", \"orbitIndex\" FROM \"passive_graph_group_nodes\" ORDER BY \"_row\";";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                int grp = r.GetInt32(0);
                Assert.InRange(grp, 0, allGroups.Count - 1);
                allGroups[grp].Members.Add((r.GetInt32(1), r.GetInt32(2), r.GetInt32(3)));
            }
        }

        return allGroups
            .Where(g => g.Graph == graphIndex)
            .Select(g => (g.X, g.Y, g.Members))
            .ToList();
    }

    private static string ReadGraphSha(string dbPath, string graphName)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT \"sha256\" FROM \"passive_graphs\" WHERE \"graph\" = $g;";
        cmd.Parameters.AddWithValue("$g", graphName);
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    private static string ReadPassiveId(string dbPath, int graphId)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT \"Id\" FROM \"PassiveSkills\" WHERE \"PassiveSkillGraphId\" = $id;";
        cmd.Parameters.AddWithValue("$id", graphId);
        return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
    }

    private static void AssertPassiveRowIsValidOrdinary(string dbPath, int graphId, string expectedName, bool expectedNotable)
    {
        var csb = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();

        using SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT "Name", "Characters", "IsNotable", "IsKeystone", "AscendancyKey", "MasteryGroup", "IsExpansion", "IsProxyPassive"
            FROM "PassiveSkills"
            WHERE "PassiveSkillGraphId" = $id;
            """;
        cmd.Parameters.AddWithValue("$id", graphId);
        using SqliteDataReader r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(expectedName, r.GetString(0));
        Assert.Equal("[]", r.GetString(1));
        Assert.Equal(expectedNotable ? 1 : 0, r.GetInt32(2));
        Assert.Equal(0, r.GetInt32(3));
        Assert.True(r.IsDBNull(4));
        Assert.True(r.IsDBNull(5));
        Assert.Equal(0, r.GetInt32(6));
        Assert.Equal(0, r.GetInt32(7));
    }

    private static byte[] BuildStatsDatBytes(IReadOnlyList<string> statIds)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["Stats"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        byte[] sentinel = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach (string statId in statIds)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, statId);
            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
    }

    private static byte[] BuildPassiveSkillsDatBytes(
        IReadOnlyList<(ushort GraphId, string Id, string Name, IReadOnlyList<(int StatRow, int Value)> Stats)> rows)
    {
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        Dat64ColumnSchema idCol = schema.Columns.Single(static c => c.Name == "Id");
        Dat64ColumnSchema nameCol = schema.Columns.Single(static c => c.Name == "Name");
        Dat64ColumnSchema gidCol = schema.Columns.Single(static c => c.Name == "PassiveSkillGraphId");
        Dat64ColumnSchema statsCol = schema.Columns.Single(static c => c.Name == "Stats");
        Dat64ColumnSchema[] valCols =
        [
            schema.Columns.Single(static c => c.Name == "Stat1Value"),
            schema.Columns.Single(static c => c.Name == "Stat2Value"),
            schema.Columns.Single(static c => c.Name == "Stat3Value"),
            schema.Columns.Single(static c => c.Name == "Stat4Value"),
            schema.Columns.Single(static c => c.Name == "Stat5Value"),
        ];

        byte[] sentinel = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(sentinel, Dat64Table.Sentinel);
        var emptyTable = new Dat64Table(0, schema.RowStride, [], sentinel, utf32Strings: false);
        var patcher = new Dat64TablePatcher(emptyTable);

        foreach (var item in rows)
        {
            byte[] row = patcher.CreateBlankRow(schema);
            patcher.SetStringFresh(row, idCol.Offset, item.Id);
            patcher.SetStringFresh(row, nameCol.Offset, item.Name);
            Dat64TablePatcher.WriteUInt16(row, gidCol.Offset, item.GraphId);
            patcher.SetForeignRowArray(row, statsCol.Offset, item.Stats.Select(static s => (ulong)s.StatRow).ToArray());
            for (int i = 0; i < item.Stats.Count && i < valCols.Length; i++)
            {
                Dat64TablePatcher.WriteInt32(row, valCols[i].Offset, item.Stats[i].Value);
            }

            patcher.AppendRow(row);
        }

        return patcher.BuildAndVerify().Serialize();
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

        public void Dispose() { }
    }
}
