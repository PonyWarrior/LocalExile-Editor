using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class Wave6RegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Wave6RegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "le-editor-wave6-reg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { /* ignore */ }
        }
    }

    private (AssetService Assets, string WorkspaceDir) CreateSession()
    {
        string wsDir = Path.Combine(_tempRoot, "ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wsDir);
        var workspace = new EditorWorkspace(wsDir, allowWrites: true);
        return (new AssetService(workspace), wsDir);
    }

    // 1. P0 (M057): PetParticleCodec lossless round-trip for real PoE 3.29 whitespace-separated .pet syntax
    [Fact]
    public void PetParticleCodec_RealPoE329Syntax_LosslessRoundTrip_AndParsesAllEmitterProperties()
    {
        string realPet = string.Join('\n',
        [
            "version 3",
            "2",
            "{",
            "\t// First emitter comment",
            "\tAxisAlignedBoxEmitter",
            "\t\"Art/particles/chests/AtlasPass/AtlasPassChest_01/textures/rays.mat\"",
            "\tmesh_filename \"\"",
            "\tblend_mode Additive",
            "\trotation_lock_type Random",
            "\tstretch 1 2 0 1 \"Linear\" 1 1 \"Linear\"",
            "\tparticle_duration 3",
            "\tcolour 4 4 0 1e-06 9.9999e-07 9.9999e-07 0 \"Flat\" 1 1e-06 9.9999e-07 9.9999e-07 0 \"Flat\"",
            "}",
            "",
            "{",
            "\tAxisAlignedBoxEmitter",
            "\t\"Art/particles/chests/AtlasPass/AtlasPassChest_01/textures/glow_flares.mat\"",
            "\tblend_mode Additive",
            "\tscale 1 2 0 9.25408 \"Linear\" 1 12.1272 \"Linear\"",
            "\temitter_duration 1",
            "}",
            "",
        ]);

        PetDocument doc = PetParticleCodec.ParseText(realPet, "metadata/chests/atlaspass/pet/atlaspasschest_01/idle/box.pet");
        Assert.Equal(3, doc.Version);
        Assert.Equal(2, doc.Sections.Count);
        Assert.Contains(doc.Sections[0].Properties, p => p.Key == "AxisAlignedBoxEmitter" && p.Value == string.Empty);
        Assert.Contains(doc.Sections[0].Properties, p => p.Key == "blend_mode" && p.Value == "Additive");
        Assert.Contains(doc.Sections[0].Properties, p => p.Key == "stretch" && p.Value == "1 2 0 1 \"Linear\" 1 1 \"Linear\"");
        Assert.Contains(doc.Sections[0].Properties, p => p.Key == "colour" && p.Value.StartsWith("4 4 0", StringComparison.Ordinal));
        Assert.Contains(doc.Sections[1].Properties, p => p.Key == "scale" && p.Value == "1 2 0 9.25408 \"Linear\" 1 12.1272 \"Linear\"");

        string formatted = PetParticleCodec.Format(doc);
        Assert.Equal(realPet, formatted);
        Assert.Empty(PetParticleCodec.ValidateText(realPet, doc.VirtualPath));

        // Even when RawLines is cleared, structured Format preserves whitespace directives without turning them into `=`.
        PetDocument stripped = doc with { RawLines = null };
        string structured = PetParticleCodec.Format(stripped);
        Assert.Contains("blend_mode Additive", structured, StringComparison.Ordinal);
        Assert.Contains("stretch 1 2 0 1 \"Linear\" 1 1 \"Linear\"", structured, StringComparison.Ordinal);
        Assert.DoesNotContain("blend_mode =", structured, StringComparison.Ordinal);
    }

    // 2. P1 (M056/M057): .hlsl and .pet visible, inspectable, and editable in StructuredAssetInspectorViewModel
    [Fact]
    public void StructuredAssetInspector_IncludesHlslAndPet_InspectsAndEditsCleanly()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string petRel = "metadata/particles/test.pet";
            string hlslRel = "shaders/test_effect.hlsl";
            assets.Workspace.WriteAtomic(petRel, Encoding.UTF8.GetBytes("version 3\n1\n{\n\tAxisAlignedBoxEmitter\n\tblend_mode Additive\n\tparticle_duration 2\n}\n"));
            assets.Workspace.WriteAtomic(hlslRel, Encoding.UTF8.GetBytes("cbuffer Globals { float4 gColor; };\nfloat4 main() : SV_Target { return gColor; }\n"));

            var vm = new StructuredAssetInspectorViewModel(assets, () => { });
            Assert.Contains(vm.Assets, a => a.VirtualPath == petRel);
            Assert.Contains(vm.Assets, a => a.VirtualPath == hlslRel);

            // Inspect & edit .pet
            vm.LoadAssetByPath(petRel);
            Assert.Contains("set_property", vm.AvailableActions);
            Assert.Contains("remove_property", vm.AvailableActions);
            Assert.Contains(vm.FilteredFields, f => f.Path.EndsWith(".blend_mode", StringComparison.OrdinalIgnoreCase));
            vm.SelectedAction = "set_property";
            vm.TargetScopeInput = vm.FilteredFields.First(f => f.Path.EndsWith(".blend_mode", StringComparison.OrdinalIgnoreCase)).Path.Split('.')[0];
            vm.EditKeyInput = "blend_mode";
            vm.EditValueInput = "Alpha";
            Assert.True(vm.TryApplyStructuredEdit());
            string updatedPet = File.ReadAllText(Path.Combine(wsDir, petRel));
            Assert.Contains("blend_mode Alpha", updatedPet, StringComparison.Ordinal);

            // Inspect & edit .hlsl
            vm.LoadAssetByPath(hlslRel);
            Assert.Contains("replace_text", vm.AvailableActions);
            Assert.Contains(vm.FilteredFields, f => f.Path == "Globals" || f.Path == "main");
            vm.SelectedAction = "replace_text";
            vm.EditKeyInput = "gColor";
            vm.EditValueInput = "gTint";
            Assert.True(vm.TryApplyStructuredEdit());
            string updatedHlsl = File.ReadAllText(Path.Combine(wsDir, hlslRel));
            Assert.Contains("gTint", updatedHlsl, StringComparison.Ordinal);
        }
    }

    // 3. P1 (M053): ShaderEnvService mat edit --action set_graph updates graphinstances[0].parent when present, falls back otherwise
    [Fact]
    public void ShaderEnvService_SetGraph_UpdatesGraphInstancesZeroParent_OrFallsBackToDefaultGraphInstance()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string withInstances = "art/test_with_gi.mat";
            string withoutInstances = "art/test_no_gi.mat";
            assets.Workspace.WriteAtomic(withInstances, Encoding.UTF8.GetBytes("""
                {
                  "version": 4,
                  "graphinstances": [
                    { "parent": "Metadata/Effects/Graphs/General/Old.fxgraph", "custom_parameters": [] }
                  ]
                }
                """));
            assets.Workspace.WriteAtomic(withoutInstances, Encoding.UTF8.GetBytes("""
                {
                  "version": 4,
                  "defaultgraphinstance": { "parent": "Metadata/Effects/Graphs/General/Old.fxgraph" }
                }
                """));

            AssetOperationResult<MaterialInspectResult> res1 = assets.ShaderEnv.EditMaterial(
                withInstances,
                "set_graph",
                stringValue: "Metadata/Effects/Graphs/General/New.fxgraph");
            Assert.True(res1.Ok);
            string json1 = LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(wsDir, withInstances)));
            using (JsonDocument doc1 = JsonDocument.Parse(json1))
            {
                Assert.Equal(
                    "Metadata/Effects/Graphs/General/New.fxgraph",
                    doc1.RootElement.GetProperty("graphinstances")[0].GetProperty("parent").GetString());
                Assert.False(doc1.RootElement.TryGetProperty("defaultgraphinstance", out _));
            }

            AssetOperationResult<MaterialInspectResult> res2 = assets.ShaderEnv.EditMaterial(
                withoutInstances,
                "set_graph",
                stringValue: "Metadata/Effects/Graphs/General/Fallback.fxgraph");
            Assert.True(res2.Ok);
            string json2 = LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(wsDir, withoutInstances)));
            using (JsonDocument doc2 = JsonDocument.Parse(json2))
            {
                Assert.Equal(
                    "Metadata/Effects/Graphs/General/Fallback.fxgraph",
                    doc2.RootElement.GetProperty("defaultgraphinstance").GetProperty("parent").GetString());
            }
        }
    }

    // 4. P1 (M053): set_graph available and executable in GUI StructuredAssetInspectorViewModel for .mat
    [Fact]
    public void StructuredAssetInspector_Mat_SupportsSetGraphAction()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string matRel = "art/gui_set_graph.mat";
            assets.Workspace.WriteAtomic(matRel, Encoding.UTF8.GetBytes("""
                {
                  "version": 4,
                  "graphinstances": [
                    { "parent": "Metadata/Effects/Graphs/General/Before.fxgraph" }
                  ]
                }
                """));

            var vm = new StructuredAssetInspectorViewModel(assets, () => { });
            vm.LoadAssetByPath(matRel);
            Assert.Contains("set_graph", vm.AvailableActions);

            vm.SelectedAction = "set_graph";
            vm.EditKeyInput = string.Empty;
            vm.EditValueInput = "Metadata/Effects/Graphs/General/After.fxgraph";
            Assert.True(vm.TryApplyStructuredEdit());

            string updated = LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.Decode(File.ReadAllBytes(Path.Combine(wsDir, matRel)));
            Assert.Contains("After.fxgraph", updated, StringComparison.Ordinal);
            Assert.DoesNotContain("Before.fxgraph", updated, StringComparison.Ordinal);
        }
    }

    // 5. P1 (M058): LiveBridgeViewModel shader-error indicator properties and collection
    [Fact]
    public void LiveBridgeViewModel_TracksAndClearsShaderErrors()
    {
        using var vm = new LiveBridgeViewModel();
        Assert.False(vm.HasShaderErrors);
        Assert.Equal(0, vm.ShaderErrorCount);
        Assert.Equal(string.Empty, vm.LatestShaderError);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.RecordShaderError("[shader_error] compile failed in test.hlsl:42");
        Assert.True(vm.HasShaderErrors);
        Assert.Equal(1, vm.ShaderErrorCount);
        Assert.Single(vm.ShaderErrors);
        Assert.Contains("test.hlsl:42", vm.LatestShaderError, StringComparison.Ordinal);
        Assert.Contains(nameof(LiveBridgeViewModel.HasShaderErrors), changed);
        Assert.Contains(nameof(LiveBridgeViewModel.ShaderErrorCount), changed);
        Assert.Contains(nameof(LiveBridgeViewModel.LatestShaderError), changed);

        vm.ClearShaderErrors();
        Assert.False(vm.HasShaderErrors);
        Assert.Equal(0, vm.ShaderErrorCount);
        Assert.Empty(vm.ShaderErrors);
    }

    // 6. P2 (M052/M053): ValidateMat warns on missing "version" and nonexistent .fxgraph reference
    [Fact]
    public void ValidateMat_WarnsOnMissingVersion_AndNonexistentFxGraph()
    {
        string matMissingVersionAndGraph = """
            {
              "graphinstances": [
                { "parent": "Metadata/Effects/Graphs/General/DoesNotExist.fxgraph" }
              ]
            }
            """;
        IReadOnlyList<EditorDiagnostic> diags = ShaderAndModValidator.ValidateMat(
            Encoding.UTF8.GetBytes(matMissingVersionAndGraph),
            "art/broken.mat",
            virtualFileExists: p => p.EndsWith("Exists.fxgraph", StringComparison.OrdinalIgnoreCase));

        Assert.Contains(diags, d => d.Code == "MAT003" && d.Severity == "warning");
        Assert.Contains(diags, d => d.Code == "MAT004" && d.Severity == "warning" && d.Message.Contains("DoesNotExist.fxgraph", StringComparison.Ordinal));
    }

    // 7. P2 (M055): GraphViewModel.AddNodeAt and ConnectNodes honor FxStage, ConnectSourcePort, ConnectTargetPort
    [Fact]
    public void GraphViewModel_FxGraph_UsesConfigurableStageAndPorts()
    {
        (AssetService assets, _) = CreateSession();
        using (assets)
        {
            string fxRel = "metadata/effects/test_ports.fxgraph";
            assets.Workspace.WriteAtomic(fxRel, LocalExile.Client.AssetPipeline.Codecs.AssetTextEncoding.EncodeUtf16LeCrlf("""
                {
                  "version": 4,
                  "shader_group": ["Default"],
                  "nodes": [
                    { "type": "One", "index": 0, "stage": "pixel", "position": [0, 0] }
                  ],
                  "links": []
                }
                """, includeBom: true));

            var vm = new GraphViewModel(assets, () => { });
            vm.LoadGraphByPath(fxRel);
            vm.FxStage = "vertex";
            vm.ConnectSourcePort = "out_rgb";
            vm.ConnectTargetPort = "in_color";

            string? addedId = vm.AddNodeAt(120, 80, nodeTypeOverride: "Multiply");
            Assert.NotNull(addedId);
            vm.ConnectNodes("One:0", addedId!);

            FxGraphInspectResult inspected = assets.ShaderEnv.InspectFxGraph(fxRel);
            Assert.Contains(inspected.Nodes, n => n.Type == "Multiply" && n.Stage == "vertex");
            Assert.Contains(inspected.Links, l => l.SourceVariable == "out_rgb" && l.DestVariable == "in_color");
        }
    }

    // 8. P2 (M056): CLI validate --json sets top-level ok: false and top-level diagnostics on exit code 4
    [Fact]
    public void CliValidateJson_SetsTopLevelOkFalse_AndDiagnosticsOnValidationFailure()
    {
        string wsDir = Path.Combine(_tempRoot, "cli-ws");
        Directory.CreateDirectory(wsDir);
        string hlslRel = "shaders/broken_cli.hlsl";
        Directory.CreateDirectory(Path.Combine(wsDir, "shaders"));
        File.WriteAllText(Path.Combine(wsDir, hlslRel.Replace('/', Path.DirectorySeparatorChar)), "float4 main() {\n  return float4(1,0,0,1);\n");

        string cliDll = Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "LocalExile.Editor.Cli", "bin",
#if DEBUG
            "Debug",
#else
            "Release",
#endif
            "net10.0", "le-editor.dll"));

        if (!File.Exists(cliDll))
        {
            return;
        }

        var psi = new ProcessStartInfo("dotnet", $"\"{cliDll}\" validate \"{hlslRel}\" --workspace \"{wsDir}\" --json")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using Process proc = Process.Start(psi)!;
        string stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();

        Assert.Equal(4, proc.ExitCode);
        using JsonDocument doc = JsonDocument.Parse(stdout);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(doc.RootElement.TryGetProperty("diagnostics", out JsonElement diags));
        Assert.True(diags.GetArrayLength() > 0);
    }

    // 9. P2 (M060): MainWindowViewModel BeginBatch/CommitBatch collapses multi-file edits into single undoable transaction
    [Fact]
    public void MainWindowViewModel_BeginBatchCommitBatch_SingleUndoRevertsBothFiles()
    {
        (AssetService assets, string wsDir) = CreateSession();
        using (assets)
        {
            string envRel = "metadata/environmentsettings/batch_test.env";
            string matRel = "art/batch_test.mat";
            assets.Workspace.WriteAtomic(envRel, Encoding.UTF8.GetBytes("{ \"fog\": { \"density\": 0.1 } }\n"));
            assets.Workspace.WriteAtomic(matRel, Encoding.UTF8.GetBytes("{ \"version\": 4, \"qa_batch\": 0 }\n"));

            using var mainVm = new MainWindowViewModel(assets);
            mainVm.BeginBatch("w6 atomic batch");
            Assert.True(mainVm.IsBatchActive);

            Assert.True(assets.ShaderEnv.PatchEnv(envRel, "fog.density", stringValue: "0.9").Ok);
            Assert.True(assets.ShaderEnv.EditMaterial(matRel, "set_property", jsonPath: "qa_batch", stringValue: "1").Ok);

            TransactionRecord? atomic = mainVm.CommitBatch();
            Assert.NotNull(atomic);
            Assert.False(mainVm.IsBatchActive);
            Assert.Equal(2, atomic!.Changes.Count);

            // Single undo reverts BOTH files.
            mainVm.ExecuteUndo();
            Assert.Contains("0.1", File.ReadAllText(Path.Combine(wsDir, envRel)), StringComparison.Ordinal);
            Assert.Contains("\"qa_batch\": 0", File.ReadAllText(Path.Combine(wsDir, matRel)), StringComparison.Ordinal);
        }
    }
}
