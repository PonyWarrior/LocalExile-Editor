using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.App;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class ClientRestartAndGraphInspectorTests : IDisposable
{
    private readonly string _workspaceDir;

    public ClientRestartAndGraphInspectorTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-f1f2-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
        SeedGraphFixtures(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    // -------------------------------------------------------------------------
    // Feature 1: CLI Parsing & Safe Sandboxed Client Restart
    // -------------------------------------------------------------------------

    [Fact]
    public void Program_ParseArgs_ParsesClientRestartAndLeceFlags()
    {
        string[] args =
        [
            "--workspace", @"C:\scratch\workspace",
            "--bundles", @"C:\scratch\bundles",
            "--live-url", "http://127.0.0.1:29401",
            "--live-token-file", @"C:\scratch\core.token",
            "--lece-url", "http://127.0.0.1:29405",
            "--lece-token-file", @"C:\scratch\lece.token",
            "--client-exe", @"C:\scratch\live-client\Game.patched.exe",
            "--client-workdir", @"C:\scratch\live-client",
            "--client-args", "--patching-server 127.0.0.1:29404",
            "--client-pid-file", @"C:\scratch\live-client\live-client.pid",
            "--lece-port", "29405",
            "--lece-overlay-dir", @"C:\scratch\workspace",
            "--allow-writes",
        ];

        EditorStartupOptions opts = LocalExile.Editor.App.Program.ParseArgs(args);

        Assert.Equal(@"C:\scratch\workspace", opts.Workspace);
        Assert.Equal(@"C:\scratch\bundles", opts.Bundles);
        Assert.Equal("http://127.0.0.1:29401", opts.LiveUrl);
        Assert.Equal(@"C:\scratch\core.token", opts.LiveTokenFile);
        Assert.Equal("http://127.0.0.1:29405", opts.LeceUrl);
        Assert.Equal(@"C:\scratch\lece.token", opts.LeceTokenFile);
        Assert.Equal(@"C:\scratch\live-client\Game.patched.exe", opts.ClientExe);
        Assert.Equal(@"C:\scratch\live-client", opts.ClientWorkdir);
        Assert.Equal("--patching-server 127.0.0.1:29404", opts.ClientArgs);
        Assert.Equal(@"C:\scratch\live-client\live-client.pid", opts.ClientPidFile);
        Assert.Equal(29405, opts.LecePort);
        Assert.Equal(@"C:\scratch\workspace", opts.LeceOverlayDir);
        Assert.True(opts.AllowWrites);
    }

    [Fact]
    public void ClientRestartGuard_IsExecutablePathMatch_EnforcesNormalizedExactPath()
    {
        string sandboxExe = Path.Combine(_workspaceDir, "live-client", "Game.patched.exe");
        string altCase = Path.Combine(_workspaceDir, "LIVE-CLIENT", "game.patched.exe");
        string unrelatedMainClient = @"F:\Games\LocalExile Client\Game.patched.exe";

        Assert.True(ClientRestartGuard.IsExecutablePathMatch(sandboxExe, altCase));
        Assert.False(ClientRestartGuard.IsExecutablePathMatch(unrelatedMainClient, sandboxExe));
        Assert.False(ClientRestartGuard.IsExecutablePathMatch(null, sandboxExe));
        Assert.False(ClientRestartGuard.IsExecutablePathMatch(sandboxExe, string.Empty));
    }

    [Fact]
    public void LiveBridgeViewModel_RestartClient_DisabledWhenUnconfigured()
    {
        using var vm = new LiveBridgeViewModel(new LiveMcpOptions(), allowWrites: true);
        Assert.False(vm.CanRestartClient);
        Assert.False(vm.RestartClientCommand.CanExecute(null));
    }

    [Fact]
    public async Task LiveBridgeViewModel_RestartClient_RefusesToKillMismatchedExecutablePath()
    {
        string sandboxExe = Path.Combine(_workspaceDir, "live-client", "Game.patched.exe");
        string pidFile = Path.Combine(_workspaceDir, "live-client", "live-client.pid");
        ClientRestartGuard.WritePidFile(pidFile, 9999);

        var runner = new FakeClientProcessRunner
        {
            ExistingFiles = { sandboxExe },
            ProcessPaths = { [9999] = @"F:\Games\LocalExile Client\Game.patched.exe" },
        };

        var cfg = new ClientRestartConfig(
            ClientExePath: sandboxExe,
            WorkingDirectory: Path.Combine(_workspaceDir, "live-client"),
            Arguments: "--patching-server 127.0.0.1:29404",
            PidFilePath: pidFile,
            LecePort: 29405,
            LeceOverlayDir: _workspaceDir);

        using var vm = new LiveBridgeViewModel(new LiveMcpOptions(), allowWrites: true, clientRestartConfig: cfg, processRunner: runner);

        Assert.True(vm.CanRestartClient);
        bool ok = await vm.RestartClientAsync(healthTimeout: TimeSpan.FromMilliseconds(200));

        Assert.False(ok);
        Assert.Empty(runner.StoppedPids);
        Assert.Equal(0, runner.StartCallCount);
        Assert.Contains("Refused to stop pid 9999", vm.StatusMessage);
        Assert.Equal(9999, ClientRestartGuard.TryReadPidFile(pidFile));
    }

    [Fact]
    public async Task LiveBridgeViewModel_RestartClient_StopsMatchedClient_RelaunchesWithLeceEnv_WritesPid_AndReconnects()
    {
        const string token = "test-lece-restart-token";
        int port = GetFreeLoopbackPort();
        using var leceServer = new StubHealthHttpServer(port, token);

        string sandboxDir = Path.Combine(_workspaceDir, "live-client");
        string sandboxExe = Path.Combine(sandboxDir, "Game.patched.exe");
        string pidFile = Path.Combine(sandboxDir, "live-client.pid");
        ClientRestartGuard.WritePidFile(pidFile, 11111);

        var runner = new FakeClientProcessRunner
        {
            ExistingFiles = { sandboxExe },
            ProcessPaths = { [11111] = sandboxExe },
            NextStartedPid = 42424,
        };

        var cfg = new ClientRestartConfig(
            ClientExePath: sandboxExe,
            WorkingDirectory: sandboxDir,
            Arguments: "--patching-server 127.0.0.1:29404",
            PidFilePath: pidFile,
            LecePort: port,
            LeceOverlayDir: _workspaceDir);

        var liveOpts = new LiveMcpOptions(
            ClientUrl: $"http://127.0.0.1:{port}",
            ClientToken: token,
            SearchDirectory: _workspaceDir,
            AllowWrites: true);

        using var vm = new LiveBridgeViewModel(liveOpts, allowWrites: true, clientRestartConfig: cfg, processRunner: runner);

        bool ok = await vm.RestartClientAsync(healthTimeout: TimeSpan.FromSeconds(3));

        Assert.True(ok);
        Assert.Equal([11111], runner.StoppedPids);
        Assert.Equal(1, runner.StartCallCount);
        Assert.Equal(sandboxExe, runner.LastStartExe);
        Assert.Equal(sandboxDir, runner.LastStartWorkdir);
        Assert.Equal("--patching-server 127.0.0.1:29404", runner.LastStartArgs);
        Assert.Equal(port.ToString(), runner.LastStartEnv["LECE_CTL_PORT"]);
        Assert.Equal(token, runner.LastStartEnv["LECE_CTL_TOKEN"]);
        Assert.Equal(_workspaceDir, runner.LastStartEnv["LECE_OVERLAY_DIR"]);
        Assert.Equal(42424, ClientRestartGuard.TryReadPidFile(pidFile));
        Assert.True(vm.IsClientConnected);
        Assert.Contains("Client restarted (pid 42424), LECE reconnected.", vm.StatusMessage);
    }

    // -------------------------------------------------------------------------
    // Feature 2: Node Property Inspector Dropdowns & End-to-End Persistence
    // -------------------------------------------------------------------------

    [Fact]
    public void GraphViewModel_AvailablePropertyKeysAndValues_AndRowClickPopulation()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        // 1. PSG format
        vm.LoadGraphByPath("tree.psg");
        Assert.True(vm.SelectNode("10"));
        Assert.Equal(["orbit", "orbitIndex", "groupX", "groupY", "groupIndex", "isRoot", "nodeId"], vm.AvailablePropertyKeys);
        Assert.DoesNotContain("nodeRole", vm.AvailablePropertyKeys);
        Assert.DoesNotContain("passiveName", vm.AvailablePropertyKeys);
        Assert.DoesNotContain("passiveId", vm.AvailablePropertyKeys);

        // Clicking an editable row populates key + value in 1 click
        GraphPropertyItem isRootRow = vm.SelectedNode!.Properties.First(p => p.Key == "isRoot");
        Assert.False(isRootRow.IsReadOnly);
        vm.SelectedPropertyItem = isRootRow;
        Assert.Equal("isRoot", vm.EditPropertyKey);
        Assert.Equal("true", vm.EditPropertyValue);
        Assert.Equal(["true", "false"], vm.AvailablePropertyValues);

        vm.EditPropertyKey = "orbit";
        Assert.Equal(["0", "1", "2", "3", "4", "5", "6"], vm.AvailablePropertyValues);

        // Clicking a read-only row does not clobber EditPropertyKey and surfaces hint
        GraphPropertyItem roleRow = vm.SelectedNode.Properties.First(p => p.Key == "nodeRole");
        Assert.True(roleRow.IsReadOnly);
        vm.SelectedPropertyItem = roleRow;
        Assert.Equal("orbit", vm.EditPropertyKey);
        Assert.Contains("PassiveSkills.datc64", vm.StatusMessage);

        // 2. FXGRAPH format
        vm.LoadGraphByPath("effect.fxgraph");
        Assert.True(vm.SelectNode("ConstantFloat4:0"));
        Assert.Equal(["stage", "type"], vm.AvailablePropertyKeys);
        vm.EditPropertyKey = "stage";
        Assert.Equal(["pixel", "vertex", "geometry", "compute"], vm.AvailablePropertyValues);
        vm.EditPropertyKey = "type";
        Assert.Contains("ConstantFloat", vm.AvailablePropertyValues);
        Assert.Contains("Texture2D", vm.AvailablePropertyValues);

        // 3. MAT format
        vm.LoadGraphByPath("sample.mat");
        Assert.True(vm.SelectNode("mat:root"));
        Assert.Contains("defaultGraphInstance", vm.AvailablePropertyKeys);
        Assert.Contains("version", vm.AvailablePropertyKeys);
        Assert.Contains("stage", vm.AvailablePropertyKeys);
        vm.EditPropertyKey = "stage";
        Assert.Equal(["pixel", "vertex", "geometry", "compute"], vm.AvailablePropertyValues);

        // 4. DGR / TGR format
        vm.LoadGraphByPath("room.dgr");
        Assert.True(vm.SelectNode("0"));
        Assert.Equal(["tag", "x", "y"], vm.AvailablePropertyKeys);
        GraphPropertyItem xRow = vm.SelectedNode!.Properties.First(p => p.Key == "x");
        vm.SelectedPropertyItem = xRow;
        Assert.Equal("x", vm.EditPropertyKey);
        Assert.Equal("1", vm.EditPropertyValue);
    }

    [Fact]
    public void GraphViewModel_PsgAllEditableProperties_ApplyAndRoundTripThroughCodec()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        vm.LoadGraphByPath("tree.psg");
        Assert.True(vm.SelectNode("20"));

        void Apply(string key, string value)
        {
            vm.EditPropertyKey = key;
            vm.EditPropertyValue = value;
            vm.ApplyNodeProperty();
        }

        Apply("orbit", "3");
        Apply("orbitIndex", "5");
        Apply("groupX", "250.5");
        Apply("groupY", "-125.25");
        Apply("isRoot", "true");
        Apply("groupIndex", "1");
        Apply("nodeId", "25");

        Assert.Equal("25", vm.SelectedNode?.Id);

        vm.SaveToWorkspace();

        byte[] savedBytes = File.ReadAllBytes(Path.Combine(_workspaceDir, "tree.psg"));
        PassiveSkillGraphDocument reparsed = PassiveSkillGraphCodec.Instance.Parse(savedBytes, "tree.psg");

        Assert.Contains(25u, reparsed.Roots);
        Assert.DoesNotContain(20u, reparsed.Roots);
        // Group 0 had groupX/groupY updated before node 20 moved to group 1
        Assert.Equal(250.5f, reparsed.Groups[0].X);
        Assert.Equal(-125.25f, reparsed.Groups[0].Y);
        // Node 10's connection 10->20 should have been rewritten to 10->25
        PassiveSkillGraphNode node10 = reparsed.Groups[0].Nodes.Single(n => n.Id == 10u);
        Assert.Contains(25u, node10.Connections);
        // Node 25 should now live in group 1 with orbit=3, orbitIndex=5
        PassiveSkillGraphNode node25 = reparsed.Groups[1].Nodes.Single(n => n.Id == 25u);
        Assert.Equal(3u, node25.Orbit);
        Assert.Equal(5u, node25.OrbitIndex);
    }

    [Fact]
    public void GraphViewModel_DgrTgrFxGraphMatEditableProperties_ApplyAndRoundTripThroughCodecs()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        // DGR: tag, x, y
        vm.LoadGraphByPath("room.dgr");
        Assert.True(vm.SelectNode("0"));
        vm.EditPropertyKey = "tag";
        vm.EditPropertyValue = "boss_arena";
        vm.ApplyNodeProperty();
        vm.EditPropertyKey = "x";
        vm.EditPropertyValue = "7";
        vm.ApplyNodeProperty();
        vm.EditPropertyKey = "y";
        vm.EditPropertyValue = "9";
        vm.ApplyNodeProperty();

        TerrainGraphDocument reparsedDgr = TerrainGraphCodec.Instance.Parse(
            File.ReadAllBytes(Path.Combine(_workspaceDir, "room.dgr")), "room.dgr");
        Assert.Equal("boss_arena", reparsedDgr.Nodes[0].Tag);
        Assert.Equal(7, reparsedDgr.Nodes[0].X);
        Assert.Equal(9, reparsedDgr.Nodes[0].Y);

        // TGR: tag, x, y
        vm.LoadGraphByPath("tile.tgr");
        Assert.True(vm.SelectNode("0"));
        vm.EditPropertyKey = "tag";
        vm.EditPropertyValue = "shore_tile";
        vm.ApplyNodeProperty();
        vm.EditPropertyKey = "x";
        vm.EditPropertyValue = "4";
        vm.ApplyNodeProperty();

        TerrainGraphDocument reparsedTgr = TerrainGraphCodec.Instance.Parse(
            File.ReadAllBytes(Path.Combine(_workspaceDir, "tile.tgr")), "tile.tgr");
        Assert.Equal("shore_tile", reparsedTgr.Nodes[0].Tag);
        Assert.Equal(4, reparsedTgr.Nodes[0].X);

        // FXGRAPH: stage, type (with automatic re-selection of renamed node ID)
        vm.LoadGraphByPath("effect.fxgraph");
        Assert.True(vm.SelectNode("ConstantFloat4:0"));
        vm.EditPropertyKey = "stage";
        vm.EditPropertyValue = "vertex";
        vm.ApplyNodeProperty();
        vm.EditPropertyKey = "type";
        vm.EditPropertyValue = "ConstantFloat3";
        vm.ApplyNodeProperty();
        Assert.Equal("ConstantFloat3:0", vm.SelectedNode?.Id);

        FxGraphDocument reparsedFx = FxGraphParser.Parse(
            File.ReadAllBytes(Path.Combine(_workspaceDir, "effect.fxgraph")), requireStrictEncoding: false);
        Assert.Equal("vertex", reparsedFx.Nodes[0].Stage);
        Assert.Equal("ConstantFloat3", reparsedFx.Nodes[0].Type);
        Assert.Equal("ConstantFloat3", reparsedFx.Links[0].Src.Type);

        // MAT: defaultGraphInstance, version, stage
        vm.LoadGraphByPath("sample.mat");
        Assert.True(vm.SelectNode("mat:root"));
        vm.EditPropertyKey = "defaultGraphInstance";
        vm.EditPropertyValue = "Art/Shaders/wet.fxgraph";
        vm.ApplyNodeProperty();
        vm.EditPropertyKey = "version";
        vm.EditPropertyValue = "5";
        vm.ApplyNodeProperty();
        vm.EditPropertyKey = "stage";
        vm.EditPropertyValue = "pixel";
        vm.ApplyNodeProperty();

        MaterialInspectResult reparsedMat = assets.ShaderEnv.InspectMaterial("sample.mat");
        Assert.Equal("Art/Shaders/wet.fxgraph", reparsedMat.DefaultGraphInstance);
        Assert.Equal(5, reparsedMat.Version);
        Assert.Equal("pixel", reparsedMat.Root?["stage"]?.GetValue<string>());
    }

    [Fact]
    public void GraphViewModel_SpatialDgrAndTgrLayout_EliminatesCardOverlap_PreservesRawCoords_AndInvertsDragCleanly()
    {
        // Dense .dgr with closely spaced and coincident room coordinates that previously stacked cards on top of each other.
        string denseDgr =
            "version 19\r\n" +
            "Size: 10 10\r\n" +
            "MasterFile: \"Metadata/Terrain/Act1/Area11Level1/master.tsi\"\r\n" +
            "Nodes: 8\r\n" +
            "Edges: 4\r\n" +
            "\"\"\r\n" +
            "Default%: 0 0 0\r\n" +
            "196 10 1 0 \"start\" R0 0 100 0 N\r\n" +
            "196 12 1 0 \"entry_adj\" R0 0 100 0 N\r\n" +
            "192 54 1 0 \"hall_a\" R0 0 100 0 N\r\n" +
            "190 56 1 0 \"hall_b\" R0 0 100 0 N\r\n" +
            "13 168 1 0 \"west_a\" R0 0 100 0 N\r\n" +
            "58 174 1 0 \"west_b\" R0 0 100 0 N\r\n" +
            "100 100 1 0 \"same_a\" R0 0 100 0 N\r\n" +
            "100 100 1 0 \"same_b\" R0 0 100 0 N\r\n" +
            "0 1 0 0\r\n" +
            "2 3 0 0\r\n" +
            "4 5 0 0\r\n" +
            "6 7 0 0\r\n";

        // Dense .tgr with 16 tightly clustered rooms inside a larger span.
        var tgrSb = new StringBuilder();
        tgrSb.AppendLine("version 19");
        tgrSb.AppendLine("Size: 20 20");
        tgrSb.AppendLine("MasterFile: \"Metadata/Terrain/Act1/Area11Level1/master.tsi\"");
        tgrSb.AppendLine("Nodes: 16");
        tgrSb.AppendLine("Edges: 15");
        tgrSb.AppendLine("\"\"");
        tgrSb.AppendLine("Default%: 0 0 0");
        for (int i = 0; i < 16; i++)
        {
            int gx = i == 15 ? 400 : 20 + (i % 4) * 5;
            int gy = i == 15 ? 400 : 20 + (i / 4) * 5;
            tgrSb.AppendLine($"{gx} {gy} 1 0 \"room_{i}\" R0 0 100 0 N");
        }

        for (int i = 0; i < 15; i++)
        {
            tgrSb.AppendLine($"{i} {i + 1} 0 0");
        }

        File.WriteAllBytes(Path.Combine(_workspaceDir, "dense_rooms.dgr"), AssetTextEncoding.EncodeForPath("dense_rooms.dgr", denseDgr));
        File.WriteAllBytes(Path.Combine(_workspaceDir, "dense_tiles.tgr"), AssetTextEncoding.EncodeForPath("dense_tiles.tgr", tgrSb.ToString()));

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        static void AssertZeroCardOverlap(GraphViewModel graphVm)
        {
            for (int i = 0; i < graphVm.Nodes.Count; i++)
            {
                for (int j = i + 1; j < graphVm.Nodes.Count; j++)
                {
                    GraphNodeViewModel a = graphVm.Nodes[i];
                    GraphNodeViewModel b = graphVm.Nodes[j];
                    bool separatedX = Math.Abs(a.X - b.X) >= GraphViewModel.SpatialCardWidth;
                    bool separatedY = Math.Abs(a.Y - b.Y) >= GraphViewModel.SpatialCardHeight;
                    Assert.True(
                        separatedX || separatedY,
                        $"Cards #{a.Id} ({a.X},{a.Y}) and #{b.Id} ({b.X},{b.Y}) overlap (card size {GraphViewModel.SpatialCardWidth}x{GraphViewModel.SpatialCardHeight}).");
                }
            }
        }

        // 1. Dense .dgr: zero card overlap + raw grid coords preserved + drag inverse transform exact
        vm.LoadGraphByPath("dense_rooms.dgr");
        Assert.Equal(8, vm.Nodes.Count);
        AssertZeroCardOverlap(vm);

        Assert.Equal(196.0, vm.Nodes[0].RawX);
        Assert.Equal(10.0, vm.Nodes[0].RawY);
        Assert.Equal(100.0, vm.Nodes[6].RawX);
        Assert.Equal(100.0, vm.Nodes[6].RawY);
        Assert.Equal(100.0, vm.Nodes[7].RawX);
        Assert.Equal(100.0, vm.Nodes[7].RawY);

        // Drag a relaxed node (node 6, originally at 100,100) by (+10, -5) grid units -> exact (110, 95) saved.
        GraphNodeViewModel relaxedNode = vm.Nodes[6];
        double targetX = relaxedNode.X + (10.0 * vm.SpatialDisplayScale);
        double targetY = relaxedNode.Y - (5.0 * vm.SpatialDisplayScale);
        vm.DragNodeTo(relaxedNode, targetX, targetY);
        Assert.Equal(110.0, relaxedNode.RawX);
        Assert.Equal(95.0, relaxedNode.RawY);
        vm.CommitNodeMove(relaxedNode);

        TerrainGraphDocument reparsedDgr = TerrainGraphCodec.Instance.Parse(
            File.ReadAllBytes(Path.Combine(_workspaceDir, "dense_rooms.dgr")), "dense_rooms.dgr");
        Assert.Equal(110, reparsedDgr.Nodes[6].X);
        Assert.Equal(95, reparsedDgr.Nodes[6].Y);
        Assert.Equal(100, reparsedDgr.Nodes[7].X);
        Assert.Equal(100, reparsedDgr.Nodes[7].Y);

        // 2. Dense .tgr: zero card overlap across all 16 clustered rooms
        vm.LoadGraphByPath("dense_tiles.tgr");
        Assert.Equal(16, vm.Nodes.Count);
        AssertZeroCardOverlap(vm);
        Assert.Equal(400.0, vm.Nodes[15].RawX);
        Assert.Equal(400.0, vm.Nodes[15].RawY);
    }

    [Fact]
    public void WorkspaceFileEntry_DisplayFileNameAndDirectory_SplitNestedAndRootPaths()
    {
        var nested = new WorkspaceFileEntry("metadata/terrain/act1/area11level1/graph_1.dgr", "stock", 128, ".dgr");
        Assert.Equal("graph_1.dgr", nested.DisplayFileName);
        Assert.Equal("metadata/terrain/act1/area11level1", nested.DisplayDirectory);
        Assert.True(nested.HasDisplayDirectory);

        var root = new WorkspaceFileEntry("tree.psg", "workspace", 64, ".psg");
        Assert.Equal("tree.psg", root.DisplayFileName);
        Assert.Equal(string.Empty, root.DisplayDirectory);
        Assert.False(root.HasDisplayDirectory);
    }

    // -------------------------------------------------------------------------
    // Helpers & Stubs
    // -------------------------------------------------------------------------

    private static void SeedGraphFixtures(string dir)
    {
        var psgDoc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 12, 40],
            Roots: [10u],
            Groups:
            [
                new PassiveSkillGraphGroup(
                    0f, 0f, 0u, 0u, 0,
                    [
                        new PassiveSkillGraphNode(10u, 0u, 0u, [20u]),
                        new PassiveSkillGraphNode(20u, 1u, 2u, []),
                    ]),
                new PassiveSkillGraphGroup(
                    500f, 200f, 0u, 0u, 0,
                    [
                        new PassiveSkillGraphNode(30u, 0u, 0u, []),
                    ]),
            ]);
        File.WriteAllBytes(Path.Combine(dir, "tree.psg"), PassiveSkillGraphCodec.Instance.Write(psgDoc));

        string dgrText = "version 19\r\nNodes: 2\r\nEdges: 1\r\n1 2 0 \"start\"\r\n3 4 0 \"end\"\r\n0 1 0 0\r\n";
        File.WriteAllBytes(Path.Combine(dir, "room.dgr"), AssetTextEncoding.EncodeForPath("room.dgr", dgrText));
        File.WriteAllBytes(Path.Combine(dir, "tile.tgr"), AssetTextEncoding.EncodeForPath("tile.tgr", dgrText));

        var fxDoc = new FxGraphDocument(
            Version: 2,
            ShaderGroup: ["Default"],
            Nodes:
            [
                new FxGraphNode("ConstantFloat4", 0, "pixel", [40, 40]),
                new FxGraphNode("AlbedoColor", 1, "pixel", [280, 40]),
            ],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("ConstantFloat4", 0, "pixel", "value"),
                    new FxGraphEndpoint("AlbedoColor", 1, "pixel", "color")),
            ]);
        File.WriteAllBytes(Path.Combine(dir, "effect.fxgraph"), FxGraphParser.Write(fxDoc));

        string matText = "{\n  \"version\": 4,\n  \"defaultgraphinstance\": {\n    \"parent\": \"Art/Shaders/base.fxgraph\"\n  }\n}\n";
        File.WriteAllBytes(Path.Combine(dir, "sample.mat"), AssetTextEncoding.EncodeForPath("sample.mat", matText));
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class FakeClientProcessRunner : IClientProcessRunner
    {
        public HashSet<string> ExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, string> ProcessPaths { get; } = [];
        public List<int> StoppedPids { get; } = [];
        public int NextStartedPid { get; set; } = 12345;
        public int StartCallCount { get; private set; }
        public string? LastStartExe { get; private set; }
        public string? LastStartWorkdir { get; private set; }
        public string? LastStartArgs { get; private set; }
        public Dictionary<string, string> LastStartEnv { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

        public bool FileExists(string path) => ExistingFiles.Contains(path);

        public string? TryGetProcessExecutablePath(int pid) =>
            ProcessPaths.TryGetValue(pid, out string? path) ? path : null;

        public bool TryStopProcess(int pid, int gracefulTimeoutMs = 3000, int killTimeoutMs = 5000)
        {
            StoppedPids.Add(pid);
            ProcessPaths.Remove(pid);
            return true;
        }

        public int StartProcess(
            string exePath,
            string? workingDirectory,
            string? arguments,
            IReadOnlyDictionary<string, string> environmentVariables)
        {
            StartCallCount++;
            LastStartExe = exePath;
            LastStartWorkdir = workingDirectory;
            LastStartArgs = arguments;
            LastStartEnv = new Dictionary<string, string>(environmentVariables, StringComparer.OrdinalIgnoreCase);
            ProcessPaths[NextStartedPid] = exePath;
            return NextStartedPid;
        }
    }

    private sealed class StubHealthHttpServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loopTask;

        public StubHealthHttpServer(int port, string expectedToken)
        {
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loopTask = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await _listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    string? auth = ctx.Request.Headers["Authorization"];
                    bool authorized = string.Equals(auth, $"Bearer {expectedToken}", StringComparison.Ordinal);
                    if (!authorized)
                    {
                        ctx.Response.StatusCode = 401;
                        ctx.Response.Close();
                        continue;
                    }

                    byte[] payload = Encoding.UTF8.GetBytes(new JsonObject
                    {
                        ["ok"] = true,
                        ["version"] = "1.0-test",
                        ["capabilities"] = new JsonArray("overlay/memory-file", "overlay/hot-reload"),
                    }.ToJsonString());
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = payload.Length;
                    await ctx.Response.OutputStream.WriteAsync(payload).ConfigureAwait(false);
                    ctx.Response.Close();
                }
            });
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { /* ignore */ }
            try { _listener.Close(); } catch { /* ignore */ }
            try { _loopTask.Wait(500); } catch { /* ignore */ }
            _cts.Dispose();
        }
    }
}
