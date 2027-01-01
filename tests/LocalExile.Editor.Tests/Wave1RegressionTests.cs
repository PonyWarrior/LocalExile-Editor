using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.Mcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave1RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave1RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave1-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void EditorWorkspace_ResolveBundlesRoot_AcceptsDirectBundles2Directory()
    {
        string clientRoot = Path.Combine(_tempRoot, "ClientA");
        string bundles2 = Path.Combine(clientRoot, "Bundles2");
        Directory.CreateDirectory(bundles2);
        File.WriteAllBytes(Path.Combine(bundles2, "_.index.bin"), [1, 2, 3]);

        string resolvedFromDirect = EditorWorkspace.ResolveBundlesRoot(bundles2);
        string resolvedFromParent = EditorWorkspace.ResolveBundlesRoot(clientRoot);

        Assert.Equal(Path.GetFullPath(clientRoot), resolvedFromDirect);
        Assert.Equal(Path.GetFullPath(clientRoot), resolvedFromParent);
    }

    private sealed class FakeStockArchive(IReadOnlyDictionary<string, byte[]> files, bool throwPipeEnded = false) : IGameArchiveReader
    {
        public int FileCount => files.Count;

        public bool FileExists(string virtualPath) => files.ContainsKey(virtualPath.Replace('\\', '/').ToLowerInvariant());

        public bool TryReadFile(string virtualPath, out byte[] data)
        {
            if (throwPipeEnded)
            {
                throw new IOException("The pipe has been ended.");
            }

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

    [Fact]
    public void EditorWorkspace_SurfacesActionableOozErrorInsteadOfRawPipeEnded()
    {
        string oozDir = Path.Combine(_tempRoot, "Tools", "ooz");
        Directory.CreateDirectory(oozDir);
        string workerPath = Path.Combine(oozDir, "ooz_worker.mjs");
        File.WriteAllText(workerPath, "import 'ooz-wasm';");

        string? prevEnv = Environment.GetEnvironmentVariable("LOCALEXILE_OOZ_WORKER");
        try
        {
            Environment.SetEnvironmentVariable("LOCALEXILE_OOZ_WORKER", workerPath);
            using var ws = new EditorWorkspace(
                Path.Combine(_tempRoot, "ws"),
                new FakeStockArchive(new Dictionary<string, byte[]>(), throwPipeEnded: true),
                allowWrites: false);

            var ex = Assert.Throws<EditorException>(() => ws.TryReadBytes("data/passiveskills.datc64", out _, out _));
            Assert.Equal(EditorErrorCodes.InternalError, ex.ErrorCode);
            Assert.Contains("ERR_MODULE_NOT_FOUND", ex.Message, StringComparison.Ordinal);
            Assert.Contains("ooz-wasm", ex.Message, StringComparison.Ordinal);
            Assert.Contains("npm ci", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOCALEXILE_OOZ_WORKER", prevEnv);
        }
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

    [Fact]
    public void PsgService_RejectsOutOfRangeOrbitAndOrbitIndex()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-orbit");
        using var ws = new EditorWorkspace(wsDir, bundlesRoot: null, allowWrites: true);
        ws.WriteAtomic("metadata/passiveskillgraph.psg", BuildMinimalPsg(
            new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(10, 0, 0, [])])));

        using var assets = new AssetService(ws);

        var addBadOrbitIdx = assets.Psg.Edit("metadata/passiveskillgraph.psg", new PsgEditRequest(
            Action: "add_node",
            NodeId: 20,
            GroupIndex: 0,
            Orbit: 1,
            OrbitIndex: 99));
        Assert.False(addBadOrbitIdx.Ok);
        Assert.Contains(addBadOrbitIdx.Diagnostics ?? [], d => d.Code == "PSG_INVALID_ORBIT_INDEX");

        var addBadOrbit = assets.Psg.AddNode("metadata/passiveskillgraph.psg", nodeId: 21, groupIndex: 0, orbit: 99, orbitIndex: 0);
        Assert.False(addBadOrbit.Ok);
        Assert.Contains(addBadOrbit.Diagnostics ?? [], d => d.Code == "PSG_INVALID_ORBIT");
    }

    [Fact]
    public void PsgService_ConnectBidirectional_DisconnectMissing_AndAddRootDiff()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-edges");
        using var ws = new EditorWorkspace(wsDir, bundlesRoot: null, allowWrites: true);
        ws.WriteAtomic("metadata/passiveskillgraph.psg", BuildMinimalPsg(
            new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [
                new PassiveSkillGraphNode(10, 0, 0, []),
                new PassiveSkillGraphNode(20, 1, 0, []),
                new PassiveSkillGraphNode(30, 1, 1, []),
            ])));

        using var assets = new AssetService(ws);

        var conn = assets.Psg.Edit("metadata/passiveskillgraph.psg", new PsgEditRequest(
            Action: "connect",
            NodeId: 10,
            TargetNodeId: 20,
            Bidirectional: true));
        Assert.True(conn.Ok);

        PassiveSkillGraphDocument after = PassiveSkillGraphCodec.Instance.Parse(
            ws.ReadBytes("metadata/passiveskillgraph.psg", out _),
            "metadata/passiveskillgraph.psg");
        Assert.Contains(20u, after.Groups[0].Nodes.First(n => n.Id == 10).Connections);
        Assert.Contains(10u, after.Groups[0].Nodes.First(n => n.Id == 20).Connections);

        var ex = Assert.Throws<EditorException>(() =>
            assets.Psg.Edit("metadata/passiveskillgraph.psg", new PsgEditRequest(
                Action: "disconnect",
                NodeId: 10,
                TargetNodeId: 30)));
        Assert.Equal(EditorErrorCodes.NotFound, ex.ErrorCode);

        var badRoot = assets.Psg.Edit("metadata/passiveskillgraph.psg", new PsgEditRequest(
            Action: "add_root",
            NodeId: 9999));
        Assert.False(badRoot.Ok);
        Assert.DoesNotContain(badRoot.Diff?.Changes ?? [], e => e.Kind == "added");
    }

    [Fact]
    public void PsgService_WithOverlayPassiveSkills_ReportsMissingNodeError()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-stock-missing");
        var psgBytes = BuildMinimalPsg(
            new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(10, 0, 0, [])]));
        Dat64TableSchema schema = Dat64SchemaRegistry.LoadDefault329().Tables["PassiveSkills"];
        byte[] emptyPassiveDat = new Dat64Table(0, schema.RowStride, [], [0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB, 0xBB]).Serialize();

        using var ws = new EditorWorkspace(wsDir, bundlesRoot: null, allowWrites: true);
        ws.WriteAtomic("metadata/passiveskillgraph.psg", psgBytes);
        ws.WriteAtomic(DataTableService.PassiveSkillsDatPath, emptyPassiveDat);
        using var assets = new AssetService(ws);

        var validation = assets.Psg.Validate("metadata/passiveskillgraph.psg");
        Assert.False(validation.Valid);
        Assert.Contains(validation.Diagnostics, d => d.Code == "PSG_UNKNOWN_PASSIVE_SKILL" && d.Severity == "error");
    }

    [Fact]
    public void DataTableEditorViewModel_DoesNotCapAt500DatFiles()
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 620; i++)
        {
            files[$"data/a_{i:D4}.datc64"] = [];
        }
        files["data/passiveskills.datc64"] = [];

        string wsDir = Path.Combine(_tempRoot, "ws-datcap");
        using var ws = new EditorWorkspace(wsDir, new FakeStockArchive(files), allowWrites: false);
        using var assets = new AssetService(ws);

        var vm = new DataTableEditorViewModel(assets, static () => { });
        vm.RefreshDatabases();

        Assert.True(vm.Databases.Count >= 621);
        Assert.Contains(vm.Databases, p => p.Equals("data/passiveskills.datc64", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void McpServer_UsesDefaultServerDbPathFromCliFlag()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-mcp");
        using var ws = new EditorWorkspace(wsDir, bundlesRoot: null, allowWrites: true);
        using var assets = new AssetService(ws);
        string fakeDb = Path.Combine(_tempRoot, "client.db");

        var server = new McpServer(assets, defaultServerDbPath: fakeDb);
        Assert.NotNull(server);
    }

    [Fact]
    public void GraphViewModel_DefaultsConnectBidirectionalTrue_AndAddGroupWorks()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-gvm");
        using var ws = new EditorWorkspace(wsDir, bundlesRoot: null, allowWrites: true);
        ws.WriteAtomic("metadata/passiveskillgraph.psg", BuildMinimalPsg(
            new PassiveSkillGraphGroup(0, 0, 0, 0, 0, [new PassiveSkillGraphNode(10, 0, 0, [])])));

        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        Assert.True(vm.ConnectBidirectional);
        Assert.NotEmpty(vm.GraphAssets);
        vm.SelectedGraphAsset = vm.GraphAssets[0];
        Assert.True(vm.IsPsgLoaded);

        int initialGroups = vm.Groups.Count;
        vm.AddGroup();
        Assert.Equal(initialGroups + 1, vm.Groups.Count);
        Assert.Contains("Added group", vm.StatusMessage, StringComparison.Ordinal);
    }
}
