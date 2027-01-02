using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Tools;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Phase3ServicesAndMcpTests : IDisposable
{
    private readonly string _workspaceDir;
    private readonly string _mcpDllPath;

    public Phase3ServicesAndMcpTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-p3-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
        _mcpDllPath = Path.Combine(AppContext.BaseDirectory, "le-editor-mcp.dll");
        SeedPhase3Fixtures(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void WorkspaceTransactionLog_StageDiffCommitDiscardUndoRedo()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        var log = new WorkspaceTransactionLog(ws);

        string beforeEnv = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env"))));

        // Stage edit & preview unified diff without touching disk
        log.StageTextEdit("zone.env", "{\n  \"fog\": {\n    \"density\": 0.9\n  }\n}\n", "stage_env");
        log.StageTextEdit("notes.txt", "hello world\n", "stage_new");

        Assert.True(log.HasStagedChanges);
        Assert.Equal(2, log.StagedCount);

        WorkspaceDiffResult pending = log.GetPendingDiff();
        Assert.Equal(2, pending.Files.Count);
        Assert.Contains("--- a/zone.env", pending.UnifiedDiff);
        Assert.Contains("+++ b/zone.env", pending.UnifiedDiff);
        Assert.Contains("\"density\": 0.9", pending.UnifiedDiff);
        Assert.False(File.Exists(Path.Combine(_workspaceDir, "notes.txt")));

        // Discard clears staged edits without mutating disk
        IReadOnlyList<string> discarded = log.DiscardAll();
        Assert.Equal(2, discarded.Count);
        Assert.False(log.HasStagedChanges);
        Assert.Equal(beforeEnv, AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env")))));

        // Stage again and commit
        log.StageTextEdit("zone.env", "{\n  \"fog\": {\n    \"density\": 0.75\n  }\n}\n", "commit_env");
        log.StageTextEdit("new_file.txt", "created\n", "commit_new");
        WorkspaceCommitResult committed = log.CommitAll("batch_commit");

        Assert.Equal(2, committed.CommittedPaths.Count);
        Assert.Equal(1, log.UndoCount);
        Assert.Equal(0, log.StagedCount);
        Assert.True(File.Exists(Path.Combine(_workspaceDir, "new_file.txt")));

        // Undo restores zone.env and removes new_file.txt
        log.Undo();
        Assert.Equal(0, log.UndoCount);
        Assert.Equal(1, log.RedoCount);
        Assert.False(File.Exists(Path.Combine(_workspaceDir, "new_file.txt")));
        Assert.Equal(beforeEnv, AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env")))));

        // Redo re-applies both files
        log.Redo();
        Assert.Equal(1, log.UndoCount);
        Assert.Equal(0, log.RedoCount);
        Assert.True(File.Exists(Path.Combine(_workspaceDir, "new_file.txt")));
    }

    [Fact]
    public void WorkspaceTransactionLog_ReadOnlyWorkspace_RejectsCommit()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: false);
        var log = new WorkspaceTransactionLog(ws);

        EditorException stageEx = Assert.Throws<EditorException>(() => log.StageTextEdit("zone.env", "{\"fog\": {}}\n"));
        Assert.Equal(EditorErrorCodes.ReadOnlyMode, stageEx.ErrorCode);

        EditorException discardEx = Assert.Throws<EditorException>(() => log.DiscardAll());
        Assert.Equal(EditorErrorCodes.ReadOnlyMode, discardEx.ErrorCode);

        EditorException ex = Assert.Throws<EditorException>(() => log.CommitAll());
        Assert.Equal(EditorErrorCodes.ReadOnlyMode, ex.ErrorCode);
    }

    [Fact]
    public void PsgService_AddConnectValidateSaveAndEdgeIntegrity()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        PsgValidateResult initialVal = assets.Psg.Validate("tree.psg");
        Assert.True(initialVal.Valid);
        Assert.Equal(2, initialVal.NodeCount);

        // Add node 300
        AssetOperationResult<PsgInspectResult> added = assets.Psg.AddNode("tree.psg", nodeId: 300, groupIndex: 0, orbit: 1, orbitIndex: 2);
        Assert.True(added.Ok);
        Assert.Equal(3, added.Data!.TotalNodes);

        // Duplicate node ID rejected
        AssetOperationResult<PsgInspectResult> dup = assets.Psg.AddNode("tree.psg", nodeId: 300, groupIndex: 0);
        Assert.False(dup.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, dup.ErrorCode);

        // Self-loop rejected
        AssetOperationResult<PsgInspectResult> selfLoop = assets.Psg.ConnectNodes("tree.psg", 300, 300);
        Assert.False(selfLoop.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, selfLoop.ErrorCode);

        // Missing target node rejected
        EditorException missing = Assert.Throws<EditorException>(() => assets.Psg.ConnectNodes("tree.psg", 300, 9999));
        Assert.Equal(EditorErrorCodes.NotFound, missing.ErrorCode);

        // Valid bidirectional connect
        AssetOperationResult<PsgInspectResult> connected = assets.Psg.ConnectNodes("tree.psg", 100, 300, bidirectional: true);
        Assert.True(connected.Ok);
        PsgInspectResult after = assets.Psg.Inspect("tree.psg", nodeId: 300);
        Assert.NotNull(after.FilteredAdjacency);
        Assert.Contains(100u, after.FilteredAdjacency![300]);

        // Dangling edge detected by Save/Validate
        PassiveSkillGraphDocument brokenDoc = new(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6],
            Roots: [100],
            Groups: [new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0, [new PassiveSkillGraphNode(100, 0, 0, [8888])])]);
        AssetOperationResult<PsgInspectResult> saveBroken = assets.Psg.Save("tree.psg", brokenDoc);
        Assert.False(saveBroken.Ok);
        Assert.Equal(EditorErrorCodes.ValidationFailed, saveBroken.ErrorCode);
    }

    [Fact]
    public void ObjAndGealService_InheritanceChainAndAstValidation()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: false);
        using var assets = new AssetService(ws);

        ObjInheritanceChainResult chain = assets.Obj.ResolveInheritanceChain("derived.ao");
        Assert.False(chain.CycleDetected);
        Assert.Empty(chain.MissingParents);
        Assert.Equal(2, chain.Chain.Count);
        Assert.Equal("base.ot", chain.Chain[0].VirtualPath);
        Assert.Equal("derived.ao", chain.Chain[1].VirtualPath);

        // Effective merged entries include inherited 'armor' and overridden 'life'
        ObjEntryDto baseSec = Assert.Single(chain.EffectiveDocument.Entries, e => e.Kind == "section" && e.Name == "Base");
        Assert.Contains(baseSec.Entries!, e => e.Key == "armor" && e.Value == "50");
        Assert.Contains(baseSec.Entries!, e => e.Key == "life" && e.Value == "250");

        // Embedded GEAL inspection & validation on .ao
        GealInspectResult aoGeal = assets.Obj.InspectGeal("derived.ao");
        Assert.Equal(1, aoGeal.ScriptCount);
        Assert.Equal("on_hit", aoGeal.Scripts[0].Key);
        Assert.True(aoGeal.Scripts[0].StatementCount >= 1);

        GealValidateResult gealFileVal = assets.Obj.ValidateGeal("sample.geal");
        Assert.True(gealFileVal.Valid);
        Assert.Equal(1, gealFileVal.ScriptCount);
        Assert.Contains("play_effect", gealFileVal.FormattedSource);

        // Invalid GEAL syntax returns diagnostic
        GealValidateResult badGeal = assets.Obj.ValidateGeal(scriptSource: "if (x == ) { @@@ }");
        Assert.False(badGeal.Valid);
        Assert.Contains(badGeal.Diagnostics, d => d.Code == "GEAL000" && d.Severity == "error");
    }

    [Fact]
    public void ShaderEnvService_InspectMaterialFxGraphAndPatchEnv()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);

        MaterialInspectResult mat = assets.ShaderEnv.InspectMaterial("sample.mat");
        Assert.True(mat.IsJson);
        Assert.Contains("Art/Shaders/sample.fxgraph", mat.ReferencedFxGraphs);
        Assert.Contains("Art/Textures/albedo.dds", mat.ReferencedTextures);
        Assert.DoesNotContain(mat.Diagnostics, d => d.Severity == "error");
        Assert.All(mat.Diagnostics, d => Assert.Equal("MAT004", d.Code));

        FxGraphInspectResult fxg = assets.ShaderEnv.InspectFxGraph("sample.fxgraph");
        Assert.Equal(4, fxg.Version);
        Assert.True(fxg.NodeCount >= 2);
        Assert.True(fxg.LinkCount >= 1);

        FxGraphValidateResult fxgVal = assets.ShaderEnv.ValidateFxGraph("sample.fxgraph", requireStrictEncoding: true);
        Assert.True(fxgVal.Valid);

        EnvInspectResult envBefore = assets.ShaderEnv.InspectEnv("zone.env");
        Assert.Contains("fog", envBefore.TopLevelKeys);

        AssetOperationResult<EnvInspectResult> patched = assets.ShaderEnv.PatchEnv("zone.env", "fog.color", stringValue: "#112233");
        Assert.True(patched.Ok);
        Assert.Empty(AssetTextEncoding.ValidateUtf16LeCrlf(File.ReadAllBytes(Path.Combine(_workspaceDir, "zone.env")), expectBom: true));

        EnvInspectResult envAfter = assets.ShaderEnv.InspectEnv("zone.env");
        Assert.Equal("#112233", envAfter.Root["fog"]!["color"]!.GetValue<string>());
    }

    [Fact]
    public void ExternalToolRegistry_DetectsCustomPathBinariesAndBuildsSafeArgs()
    {
        string fakeBinDir = Path.Combine(_workspaceDir, "fake-bin");
        Directory.CreateDirectory(fakeBinDir);
        string ext = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".exe" : string.Empty;
        File.WriteAllBytes(Path.Combine(fakeBinDir, "blender" + ext), [0x00]);
        File.WriteAllBytes(Path.Combine(fakeBinDir, "ffmpeg" + ext), [0x00]);

        var registry = new ExternalToolRegistry([fakeBinDir]);
        ExternalToolsReport report = registry.DetectAll();

        Assert.Equal(4, report.TotalCount);
        Assert.Equal(2, report.AvailableCount);
        Assert.True(registry.Detect("blender")!.Available);
        Assert.True(registry.Detect("ffmpeg")!.Available);
        Assert.False(registry.Detect("vgmstream-cli")!.Available);
        Assert.False(registry.Detect("ffprobe")!.Available);

        IReadOnlyList<string> blenderArgs = ExternalToolRegistry.BuildBlenderGlbArgs("mesh.glb", background: true);
        Assert.Contains("--background", blenderArgs);
        Assert.Contains("--python-expr", blenderArgs);

        IReadOnlyList<string> vgmArgs = ExternalToolRegistry.BuildVgmstreamDecodeArgs("sfx.bank", "out.wav", subsongIndex: 3);
        Assert.Equal(["-s", "3", "-o", "out.wav", "sfx.bank"], vgmArgs);

        IReadOnlyList<string> ffmpegArgs = ExternalToolRegistry.BuildFfmpegTranscodeToOggArgs("in.wav", "out.ogg", quality: 7);
        Assert.Contains("libvorbis", ffmpegArgs);
        Assert.Contains("7", ffmpegArgs);

        IReadOnlyList<string> ffprobeArgs = ExternalToolRegistry.BuildFfprobeInspectArgs("intro.bk2");
        Assert.Contains("json", ffprobeArgs);
        Assert.Equal("intro.bk2", ffprobeArgs[^1]);
    }

    [Fact]
    public async Task StdioMcp_Phase3Tools_ReadOnlyDenialAndAllowWritesExecution()
    {
        // 1. Read-only mode: read tools succeed, mutating tools rejected with ERR_READ_ONLY_MODE
        using (var roClient = StdioClient.Start(_mcpDllPath, _workspaceDir, allowWrites: false))
        {
            _ = await roClient.RequestAsync(1, "initialize", new JsonObject());

            JsonObject listResp = await roClient.RequestAsync(2, "tools/list", new JsonObject());
            var toolNames = listResp["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(LocalExile.Editor.Mcp.McpToolCatalog.All.Count, toolNames.Count);

            string[] phase3Tools =
            [
                "obj_resolve_inheritance", "geal_inspect", "geal_validate",
                "psg_inspect", "psg_validate", "psg_add_node", "psg_connect_nodes",
                "mat_inspect", "fxgraph_inspect", "env_inspect", "env_patch",
                "workspace_diff", "workspace_undo", "workspace_redo",
                "external_tools_status",
            ];
            foreach (string t in phase3Tools)
            {
                Assert.Contains(t, toolNames);
            }

            // Read-only tools succeed
            JsonObject inh = await roClient.CallToolAsync(3, "obj_resolve_inheritance", new JsonObject { ["path"] = "derived.ao" });
            Assert.True(inh["ok"]!.GetValue<bool>());
            Assert.Equal(2, inh["data"]!["chain"]!.AsArray().Count);

            JsonObject extTools = await roClient.CallToolAsync(4, "external_tools_status", new JsonObject());
            Assert.True(extTools["ok"]!.GetValue<bool>());
            Assert.Equal(4, extTools["data"]!["totalCount"]!.GetValue<int>());

            // Mutating tools denied in --read-only
            JsonObject denyPsgAdd = await roClient.CallToolAsync(5, "psg_add_node", new JsonObject { ["path"] = "tree.psg", ["nodeId"] = 500, ["groupIndex"] = 0 }, expectToolError: true);
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, denyPsgAdd["errorCode"]!.GetValue<string>());

            JsonObject denyPsgConnect = await roClient.CallToolAsync(6, "psg_connect_nodes", new JsonObject { ["path"] = "tree.psg", ["fromNodeId"] = 100, ["toNodeId"] = 200 }, expectToolError: true);
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, denyPsgConnect["errorCode"]!.GetValue<string>());

            JsonObject denyEnvPatch = await roClient.CallToolAsync(7, "env_patch", new JsonObject { ["path"] = "zone.env", ["jsonPath"] = "fog.density", ["stringValue"] = "0.8" }, expectToolError: true);
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, denyEnvPatch["errorCode"]!.GetValue<string>());

            JsonObject denyUndo = await roClient.CallToolAsync(8, "workspace_undo", new JsonObject(), expectToolError: true);
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, denyUndo["errorCode"]!.GetValue<string>());

            JsonObject denyRedo = await roClient.CallToolAsync(9, "workspace_redo", new JsonObject(), expectToolError: true);
            Assert.Equal(EditorErrorCodes.ReadOnlyMode, denyRedo["errorCode"]!.GetValue<string>());
        }

        // 2. Allow-writes mode: full Phase 3 tool lifecycle over stdio JSON-RPC
        using (var rwClient = StdioClient.Start(_mcpDllPath, _workspaceDir, allowWrites: true))
        {
            _ = await rwClient.RequestAsync(1, "initialize", new JsonObject());

            JsonObject gealInsp = await rwClient.CallToolAsync(2, "geal_inspect", new JsonObject { ["path"] = "derived.ao" });
            Assert.True(gealInsp["ok"]!.GetValue<bool>());
            Assert.Equal(1, gealInsp["data"]!["scriptCount"]!.GetValue<int>());

            JsonObject gealVal = await rwClient.CallToolAsync(3, "geal_validate", new JsonObject { ["path"] = "sample.geal" });
            Assert.True(gealVal["ok"]!.GetValue<bool>());
            Assert.True(gealVal["data"]!["valid"]!.GetValue<bool>());

            JsonObject psgVal = await rwClient.CallToolAsync(4, "psg_validate", new JsonObject { ["path"] = "tree.psg" });
            Assert.True(psgVal["ok"]!.GetValue<bool>());
            Assert.True(psgVal["data"]!["valid"]!.GetValue<bool>());

            JsonObject psgAdd = await rwClient.CallToolAsync(5, "psg_add_node", new JsonObject { ["path"] = "tree.psg", ["nodeId"] = 400, ["groupIndex"] = 0, ["orbit"] = 1, ["orbitIndex"] = 4 });
            Assert.True(psgAdd["ok"]!.GetValue<bool>());
            Assert.Equal(3, psgAdd["data"]!["totalNodes"]!.GetValue<int>());

            JsonObject psgConn = await rwClient.CallToolAsync(6, "psg_connect_nodes", new JsonObject { ["path"] = "tree.psg", ["fromNodeId"] = 100, ["toNodeId"] = 400, ["bidirectional"] = true });
            Assert.True(psgConn["ok"]!.GetValue<bool>());

            JsonObject matInsp = await rwClient.CallToolAsync(7, "mat_inspect", new JsonObject { ["path"] = "sample.mat" });
            Assert.True(matInsp["ok"]!.GetValue<bool>());
            Assert.Single(matInsp["data"]!["referencedFxGraphs"]!.AsArray());

            JsonObject fxgInsp = await rwClient.CallToolAsync(8, "fxgraph_inspect", new JsonObject { ["path"] = "sample.fxgraph" });
            Assert.True(fxgInsp["ok"]!.GetValue<bool>());
            Assert.Equal(4, fxgInsp["data"]!["version"]!.GetValue<int>());

            JsonObject envInsp = await rwClient.CallToolAsync(9, "env_inspect", new JsonObject { ["path"] = "zone.env" });
            Assert.True(envInsp["ok"]!.GetValue<bool>());

            JsonObject envPatch = await rwClient.CallToolAsync(10, "env_patch", new JsonObject { ["path"] = "zone.env", ["jsonPath"] = "fog.density", ["stringValue"] = "0.42" });
            Assert.True(envPatch["ok"]!.GetValue<bool>());

            JsonObject wsDiff = await rwClient.CallToolAsync(11, "workspace_diff", new JsonObject());
            Assert.True(wsDiff["ok"]!.GetValue<bool>());
            Assert.True(wsDiff["data"]!["undoCount"]!.GetValue<int>() >= 3);

            JsonObject undo = await rwClient.CallToolAsync(12, "workspace_undo", new JsonObject());
            Assert.True(undo["ok"]!.GetValue<bool>());

            JsonObject redo = await rwClient.CallToolAsync(13, "workspace_redo", new JsonObject());
            Assert.True(redo["ok"]!.GetValue<bool>());
        }
    }

    private static void SeedPhase3Fixtures(string dir)
    {
        File.WriteAllBytes(Path.Combine(dir, "tree.psg"), EditorCoreTests.BuildSamplePsg());

        File.WriteAllBytes(
            Path.Combine(dir, "base.ot"),
            AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 100\n\tarmor = 50\n}\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "derived.ao"),
            AssetTextEncoding.EncodeUtf16LeCrlf(
                "version 2\nextends \"base.ot\"\nBase\n{\n\tlife = 250\n}\nGEAL\n{\n\ton_hit = {\n\t\tplay_effect(\"spark\");\n\t}\n}\n",
                includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "sample.geal"),
            AssetTextEncoding.EncodeUtf16LeCrlf("local x = 1;\nplay_effect(\"fire\", x);\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "sample.mat"),
            AssetTextEncoding.EncodeUtf16LeCrlf(
                "{\n  \"version\": 1,\n  \"defaultgraphinstance\": { \"parent\": \"Art/Shaders/sample.fxgraph\" },\n  \"textures\": [\"Art/Textures/albedo.dds\"]\n}\n",
                includeBom: true));

        const string fxGraphJson = """
            {
              "version": 4,
              "shader_group": ["Default"],
              "nodes": [
                { "type": "ConstantFloat4", "index": 0, "stage": "pixel" },
                { "type": "AlbedoColor", "index": 1, "stage": "pixel" }
              ],
              "links": [
                {
                  "src": { "type": "ConstantFloat4", "index": 0, "stage": "pixel", "variable": "value" },
                  "dst": { "type": "AlbedoColor", "index": 1, "stage": "pixel", "variable": "color" }
                }
              ]
            }
            """;
        File.WriteAllBytes(
            Path.Combine(dir, "sample.fxgraph"),
            AssetTextEncoding.EncodeUtf16LeCrlf(fxGraphJson + "\n", includeBom: true));

        File.WriteAllBytes(
            Path.Combine(dir, "zone.env"),
            AssetTextEncoding.EncodeUtf16LeCrlf("{\n  \"fog\": {\n    \"density\": 0.1\n  }\n}\n", includeBom: true));
    }

    private sealed class StdioClient : IDisposable
    {
        private readonly Process _process;

        private StdioClient(Process process) => _process = process;

        public static StdioClient Start(string mcpDllPath, string workspaceDir, bool allowWrites)
        {
            string modeFlag = allowWrites ? "--allow-writes" : "--read-only";
            var psi = new ProcessStartInfo("dotnet", $"\"{mcpDllPath}\" --workspace \"{workspaceDir}\" {modeFlag}")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
            };
            Process proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start le-editor-mcp.");
            return new StdioClient(proc);
        }

        public async Task<JsonObject> RequestAsync(int id, string method, JsonObject @params)
        {
            var req = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = @params,
            };
            await _process.StandardInput.WriteLineAsync(req.ToJsonString());
            await _process.StandardInput.FlushAsync();

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string? line = await _process.StandardOutput.ReadLineAsync(cts.Token);
            Assert.False(string.IsNullOrWhiteSpace(line), $"No stdout response from le-editor-mcp for '{method}'.");
            return JsonNode.Parse(line!)!.AsObject();
        }

        public async Task<JsonObject> CallToolAsync(int id, string name, JsonObject arguments, bool expectToolError = false)
        {
            JsonObject resp = await RequestAsync(id, "tools/call", new JsonObject
            {
                ["name"] = name,
                ["arguments"] = arguments,
            });
            JsonObject result = resp["result"]!.AsObject();
            bool isError = result["isError"]?.GetValue<bool>() ?? false;
            Assert.Equal(expectToolError, isError);
            string payloadText = result["content"]![0]!["text"]!.GetValue<string>();
            return JsonNode.Parse(payloadText)!.AsObject();
        }

        public void Dispose()
        {
            try
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(3000))
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch { /* ignore */ }
            _process.Dispose();
        }
    }
}
