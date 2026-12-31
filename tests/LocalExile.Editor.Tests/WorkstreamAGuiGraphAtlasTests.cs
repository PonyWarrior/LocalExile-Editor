using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows.Input;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.App.Controls;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class WorkstreamAGuiGraphAtlasTests : IDisposable
{
    private readonly string _workspaceDir;

    public WorkstreamAGuiGraphAtlasTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-wsa-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    // ---------------------------------------------------------------------
    // 1. Track 4 GUI Smoke Defects
    // ---------------------------------------------------------------------

    [Fact]
    public void SelectedNodeProperties_IsNullSafeAndUpdatesOnSelectionChange()
    {
        SeedPsgFixture(_workspaceDir, "metadata/passiveskillgraph.psg");
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        // Before selecting any node: non-null empty collection (prevents Avalonia binding warnings).
        Assert.Null(vm.SelectedNode);
        Assert.NotNull(vm.SelectedNodeProperties);
        Assert.Empty(vm.SelectedNodeProperties);

        var changedProps = new List<string>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
            {
                changedProps.Add(e.PropertyName);
            }
        };

        vm.LoadGraphByPath("metadata/passiveskillgraph.psg");
        Assert.Null(vm.SelectedNode);
        Assert.Empty(vm.SelectedNodeProperties);

        GraphNodeViewModel first = vm.Nodes[0];
        vm.SelectedNode = first;
        Assert.Contains(nameof(GraphViewModel.SelectedNodeProperties), changedProps);
        Assert.NotEmpty(vm.SelectedNodeProperties);
        Assert.Same(first.Properties, vm.SelectedNodeProperties);

        vm.SelectedNode = null;
        Assert.Empty(vm.SelectedNodeProperties);
    }

    [Fact]
    public void Track4XamlDefects_AreFixedInViewMarkup()
    {
        string repoRoot = LocateRepoRoot();
        string viewsDir = Path.Combine(repoRoot, "src", "LocalExile.Editor.App", "Views");

        // 1. GraphEditorView.axaml uses null-safe SelectedNodeProperties instead of SelectedNode.Properties.
        string graphAxaml = File.ReadAllText(Path.Combine(viewsDir, "GraphEditorView.axaml"));
        Assert.DoesNotContain("SelectedNode.Properties", graphAxaml, StringComparison.Ordinal);
        Assert.Contains("ItemsSource=\"{Binding SelectedNodeProperties}\"", graphAxaml, StringComparison.Ordinal);

        // 2. MainWindow.axaml widened nav rail (+24px -> 244) with CharacterEllipsis and ToolTip.Tip.
        string mainAxaml = File.ReadAllText(Path.Combine(viewsDir, "MainWindow.axaml"));
        Assert.Contains("Width=\"244\"", mainAxaml, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", mainAxaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip.Tip=\"Passive &amp; Atlas Trees (.psg)\"", mainAxaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip.Tip=\"What Changed? &amp; Snapshots\"", mainAxaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip.Tip=\"Structured Asset Inspector\"", mainAxaml, StringComparison.Ordinal);

        // 3. DataTableEditorView.axaml widens label column and constrains TextBlock inside a Grid (not StackPanel).
        string dataAxaml = File.ReadAllText(Path.Combine(viewsDir, "DataTableEditorView.axaml"));
        Assert.Contains("ColumnDefinitions=\"148,6,*\"", dataAxaml, StringComparison.Ordinal);
        Assert.Contains("ColumnDefinitions=\"*,Auto\"", dataAxaml, StringComparison.Ordinal);
        Assert.Contains("TextTrimming=\"CharacterEllipsis\"", dataAxaml, StringComparison.Ordinal);
        Assert.Contains("ToolTip.Tip=\"{Binding Column}\"", dataAxaml, StringComparison.Ordinal);

        // 4. ModPackagerView.axaml wraps Output Preview text.
        string modAxaml = File.ReadAllText(Path.Combine(viewsDir, "ModPackagerView.axaml"));
        Assert.Contains("Text=\"{Binding PackagerOutputPreview}\"", modAxaml, StringComparison.Ordinal);
        Assert.DoesNotContain("TextWrapping=\"NoWrap\"", modAxaml, StringComparison.Ordinal);
        Assert.Contains("TextWrapping=\"Wrap\"", modAxaml, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // 2. P0 #5 — Tunnel KeyDown Shortcut Shadowing
    // ---------------------------------------------------------------------

    [Fact]
    public void DeleteSelection_DisconnectsSelectedEdge_AndMainWindowDoesNotShadowPlainF()
    {
        SeedPsgFixture(_workspaceDir, "metadata/passiveskillgraph.psg");
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });
        vm.LoadGraphByPath("metadata/passiveskillgraph.psg");

        int initialEdges = vm.Edges.Count;
        Assert.True(initialEdges >= 2);

        vm.SelectedEdge = vm.Edges[0];
        Assert.True(vm.DeleteSelection());
        Assert.Equal(initialEdges - 1, vm.Edges.Count);
        Assert.Null(vm.SelectedEdge);

        // Verify MainWindow.axaml.cs routes Delete -> DeleteSelection() and moves FitView to Shift+F / Ctrl+0.
        string repoRoot = LocateRepoRoot();
        string mainCs = File.ReadAllText(Path.Combine(repoRoot, "src", "LocalExile.Editor.App", "Views", "MainWindow.axaml.cs"));
        Assert.Contains("vm.GraphEditor.DeleteSelection()", mainCs, StringComparison.Ordinal);
        Assert.DoesNotContain("RemoveSelectedNodeCommand", mainCs, StringComparison.Ordinal);
        Assert.Contains("(!ctrl && shift && e.Key == Key.F)", mainCs, StringComparison.Ordinal);
        Assert.DoesNotContain("(!ctrl && !shift && e.Key == Key.F)", mainCs, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------------
    // 3. P0 #6 — Atomic Batch Move & Delete, Copy/Paste/Duplicate, .mat Edit
    // ---------------------------------------------------------------------

    [Fact]
    public void Psg_CommitNodesMove_CreatesSingleAtomicTransactionAndUndoesCleanly()
    {
        SeedPsgFixture(_workspaceDir, "metadata/passiveskillgraph.psg");
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });
        vm.LoadGraphByPath("metadata/passiveskillgraph.psg");

        GraphNodeViewModel n20 = vm.Nodes.First(n => n.Id == "20");
        GraphNodeViewModel n30 = vm.Nodes.First(n => n.Id == "30");
        double orig20X = n20.X;
        double orig30X = n30.X;

        n20.X += 150.0;
        n20.Y += 75.0;
        n30.X += 150.0;
        n30.Y += 75.0;

        Assert.Equal(0, assets.TransactionLog.UndoCount);
        vm.CommitNodesMove([n20, n30]);

        // Single atomic transaction for both nodes!
        Assert.Equal(1, assets.TransactionLog.UndoCount);
        Assert.Equal(orig20X + 150.0, vm.Nodes.First(n => n.Id == "20").X, 1);
        Assert.Equal(orig30X + 150.0, vm.Nodes.First(n => n.Id == "30").X, 1);

        // Single Undo restores both nodes.
        assets.Undo();
        vm.LoadSelectedGraph();
        Assert.Equal(orig20X, vm.Nodes.First(n => n.Id == "20").X, 1);
        Assert.Equal(orig30X, vm.Nodes.First(n => n.Id == "30").X, 1);
    }

    [Fact]
    public void Psg_BatchDeleteSelection_DeletesAllSelectedNodesAtomically_AndProtectsRoots()
    {
        SeedPsgFixture(_workspaceDir, "metadata/passiveskillgraph.psg");
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });
        vm.LoadGraphByPath("metadata/passiveskillgraph.psg");

        Assert.Equal(4, vm.Nodes.Count);

        // Including root node 10 must fail without mutating anything.
        vm.SelectNodes(["10", "20"]);
        Assert.False(vm.DeleteSelection());
        Assert.Equal(4, vm.Nodes.Count);
        Assert.Equal(0, assets.TransactionLog.UndoCount);

        // Multi-selecting non-root nodes 20 and 30 deletes both in ONE atomic transaction.
        vm.SelectNodes(["20", "30"]);
        Assert.True(vm.DeleteSelection());
        Assert.Equal(1, assets.TransactionLog.UndoCount);
        Assert.Equal(2, vm.Nodes.Count);
        Assert.DoesNotContain(vm.Nodes, n => n.Id == "20" || n.Id == "30");

        // Single Undo restores both deleted nodes.
        assets.Undo();
        vm.LoadSelectedGraph();
        Assert.Equal(4, vm.Nodes.Count);
    }

    [Fact]
    public void Psg_CopyPasteAndDuplicate_AllocatesNewIdsPreservesOffsetsAndInternalEdges()
    {
        SeedPsgFixture(_workspaceDir, "metadata/passiveskillgraph.psg");
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });
        vm.LoadGraphByPath("metadata/passiveskillgraph.psg");

        // Select connected non-root nodes 20 and 30 (edge 20 -> 30).
        GraphNodeViewModel n20 = vm.Nodes.First(n => n.Id == "20");
        GraphNodeViewModel n30 = vm.Nodes.First(n => n.Id == "30");
        double expectedDx = n30.X - n20.X;
        double expectedDy = n30.Y - n20.Y;

        vm.SelectNodes(["20", "30"]);
        Assert.True(vm.CopySelection());
        Assert.True(vm.HasCopiedSubgraph);

        var idsBefore = vm.Nodes.Select(n => n.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(vm.PasteSelection());
        Assert.Equal(1, assets.TransactionLog.UndoCount);
        Assert.Equal(6, vm.Nodes.Count);

        List<GraphNodeViewModel> pasted = vm.Nodes.Where(n => !idsBefore.Contains(n.Id)).ToList();
        Assert.Equal(2, pasted.Count);

        // Auto-allocated distinct IDs selected immediately after paste.
        Assert.Equal(2, vm.SelectedNodeIds.Count);
        Assert.All(pasted, p => Assert.Contains(p.Id, vm.SelectedNodeIds));

        // Relative offset preserved.
        double actualDx = pasted[1].X - pasted[0].X;
        double actualDy = pasted[1].Y - pasted[0].Y;
        Assert.Equal(expectedDx, actualDx, 1);
        Assert.Equal(expectedDy, actualDy, 1);

        // Internal edge preserved between the pasted nodes.
        Assert.Contains(vm.Edges, e =>
            (e.SourceId == pasted[0].Id && e.TargetId == pasted[1].Id)
            || (e.SourceId == pasted[1].Id && e.TargetId == pasted[0].Id));

        // Ctrl+D Duplicate also creates a single atomic transaction adding 2 more nodes.
        Assert.True(vm.DuplicateSelection());
        Assert.Equal(2, assets.TransactionLog.UndoCount);
        Assert.Equal(8, vm.Nodes.Count);
    }

    [Fact]
    public void FxGraph_BatchMoveDeleteAndCopyPaste_AreAtomic()
    {
        string fxPath = Path.Combine(_workspaceDir, "test.fxgraph");
        var fxDoc = new FxGraphDocument(
            Version: 1,
            ShaderGroup: ["Default"],
            Nodes:
            [
                new FxGraphNode("ConstantFloat", 0, "pixel", [10, 20]),
                new FxGraphNode("Multiply", 1, "pixel", [210, 20]),
            ],
            Links:
            [
                new FxGraphLink(
                    new FxGraphEndpoint("ConstantFloat", 0, "pixel", "value"),
                    new FxGraphEndpoint("Multiply", 1, "pixel", "a")),
            ]);
        File.WriteAllBytes(fxPath, FxGraphParser.Write(fxDoc));

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });
        vm.LoadGraphByPath("test.fxgraph");

        // Copy + Paste 2 connected FX nodes in 1 transaction.
        vm.SelectNodes(vm.Nodes.Select(n => n.Id).ToList());
        Assert.True(vm.DuplicateSelection());
        Assert.Equal(1, assets.TransactionLog.UndoCount);
        Assert.Equal(4, vm.Nodes.Count);
        Assert.Equal(2, vm.Edges.Count);

        // Batch move 2 pasted nodes in 1 transaction.
        List<GraphNodeViewModel> pastedNodes = vm.Nodes.Where(n => vm.SelectedNodeIds.Contains(n.Id)).ToList();
        foreach (GraphNodeViewModel n in pastedNodes)
        {
            n.X += 50;
            n.Y += 30;
        }

        vm.CommitNodesMove(pastedNodes);
        Assert.Equal(2, assets.TransactionLog.UndoCount);

        // Batch delete 2 pasted nodes in 1 transaction.
        Assert.True(vm.DeleteSelection());
        Assert.Equal(3, assets.TransactionLog.UndoCount);
        Assert.Equal(2, vm.Nodes.Count);
    }

    [Fact]
    public void MatGraph_AllowsAddConnectAndRemoveNodes()
    {
        string matPath = Path.Combine(_workspaceDir, "custom.mat");
        File.WriteAllText(matPath, """
            {
              "version": 1,
              "defaultgraphinstance": {
                "parent": "Shaders/Base.fxgraph"
              },
              "textures": {
                "albedo": "Art/Textures/albedo.dds"
              }
            }
            """);

        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });
        vm.LoadGraphByPath("custom.mat");

        Assert.True(vm.IsMatLoaded);
        Assert.True(vm.CanAddNode);
        int initialNodeCount = vm.Nodes.Count;

        // Add a new texture reference node.
        string? addedTexId = vm.AddNodeAt(400, 200, labelOverride: "Art/Textures/normal.dds");
        Assert.NotNull(addedTexId);
        Assert.Equal(initialNodeCount + 1, vm.Nodes.Count);

        // Add a second fxgraph ref and connect it to mat:root to update defaultgraphinstance.parent.
        string? addedFxId = vm.AddNodeAt(400, 320, nodeTypeOverride: "fxgraph_ref", labelOverride: "Shaders/Custom.fxgraph");
        Assert.NotNull(addedFxId);
        vm.ConnectNodes("mat:root", addedFxId!);

        MaterialInspectResult inspected = assets.ShaderEnv.InspectMaterial("custom.mat");
        Assert.Equal("Shaders/Custom.fxgraph", inspected.DefaultGraphInstance);

        // Remove the added texture ref node.
        GraphNodeViewModel? texNode = vm.Nodes.FirstOrDefault(n =>
            n.Properties.Any(p => p.Key == "path" && p.Value == "Art/Textures/normal.dds"));
        Assert.NotNull(texNode);
        vm.SelectedNode = texNode;
        Assert.True(vm.DeleteSelection());

        MaterialInspectResult afterDelete = assets.ShaderEnv.InspectMaterial("custom.mat");
        Assert.DoesNotContain("Art/Textures/normal.dds", afterDelete.ReferencedTextures);
    }

    // ---------------------------------------------------------------------
    // 4. P0 #7 + P1/P2 Atlas Tree Preview
    // ---------------------------------------------------------------------

    [Fact]
    public void PsgPreviewRules_AtlasJewelSocket_UsesJewelFrameSprite()
    {
        var jewel = new GraphNodeViewModel(
            new GraphNodeDto(
                "100",
                "Atlas Jewel Socket",
                "psg_jewel",
                0,
                0,
                new Dictionary<string, string> { ["isJewelSocket"] = "true" }),
            "psg")
        {
            IsSelected = false,
        };

        Assert.Equal(PsgPreviewRules.PassiveFrameJewelNormal, PsgPreviewRules.ResolveNodeFrameSpriteName(jewel, isAtlas: true));

        jewel.IsSelected = true;
        Assert.Equal(PsgPreviewRules.PassiveFrameJewelActive, PsgPreviewRules.ResolveNodeFrameSpriteName(jewel, isAtlas: true));
    }

    [Fact]
    public void PsgPreviewRules_AtlasBackdropWorldRect_IsAnchoredToFixedStockBounds()
    {
        var rectA = PsgPreviewRules.ComputeAtlasBackdropWorldRect(2048, 2048);
        var rectB = PsgPreviewRules.ComputeAtlasBackdropWorldRect(2048, 2048);
        Assert.Equal(rectA, rectB);

        // Center matches fixed stock Atlas bounds center.
        double expectedCenterX = (PsgPreviewRules.AtlasBackdropWorldMinX + PsgPreviewRules.AtlasBackdropWorldMaxX) * 0.5;
        double expectedCenterY = (PsgPreviewRules.AtlasBackdropWorldMinY + PsgPreviewRules.AtlasBackdropWorldMaxY) * 0.5;
        Assert.Equal(expectedCenterX, rectA.WorldX + (rectA.WorldWidth * 0.5), 4);
        Assert.Equal(expectedCenterY, rectA.WorldY + (rectA.WorldHeight * 0.5), 4);
        Assert.True(rectA.WorldWidth >= PsgPreviewRules.AtlasBackdropWorldMaxX - PsgPreviewRules.AtlasBackdropWorldMinX);
    }

    [Fact]
    public void GraphViewModel_AtlasPreviewModeToggle_AutoDefaultsByPathAndOverridesCleanly()
    {
        SeedPsgFixture(_workspaceDir, "metadata/customtree.psg");
        SeedPsgFixture(_workspaceDir, "metadata/atlasskillgraphs/atlasskillgraph.psg");
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        using var assets = new AssetService(ws);
        var vm = new GraphViewModel(assets, static () => { });

        // Custom-named PSG auto-defaults to Passive.
        vm.LoadGraphByPath("metadata/customtree.psg");
        vm.IsInGamePreview = true;
        Assert.False(vm.IsAtlasPsg);
        Assert.Equal("Passive", vm.PreviewTreeModeLabel);
        Assert.True(vm.IsPassivePreviewClassVisible);

        // Explicit toggle switches to Atlas preview mode.
        vm.ToggleAtlasPreviewModeCommand.Execute(null);
        Assert.True(vm.IsAtlasPsg);
        Assert.Equal("Atlas", vm.PreviewTreeModeLabel);
        Assert.False(vm.IsPassivePreviewClassVisible);

        // Loading an atlas-named PSG resets override and auto-defaults to Atlas.
        vm.LoadGraphByPath("metadata/atlasskillgraphs/atlasskillgraph.psg");
        Assert.True(vm.IsAtlasPsg);
        Assert.Equal("Atlas", vm.PreviewTreeModeLabel);

        // Toggle back to Passive on atlas PSG works too.
        vm.ToggleAtlasPreviewModeCommand.Execute(null);
        Assert.False(vm.IsAtlasPsg);
        Assert.Equal("Passive", vm.PreviewTreeModeLabel);
    }

    // ---------------------------------------------------------------------
    // 5. P2 Dead Commands Cleanup
    // ---------------------------------------------------------------------

    [Fact]
    public void AppViewModels_HaveZeroDeadUnwiredICommandProperties()
    {
        string repoRoot = LocateRepoRoot();
        string appDir = Path.Combine(repoRoot, "src", "LocalExile.Editor.App");
        string[] appFiles = Directory.GetFiles(appDir, "*.*", SearchOption.AllDirectories)
            .Where(static p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                            || p.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assembly appAssembly = typeof(MainWindowViewModel).Assembly;
        Type[] vmTypes = appAssembly.GetTypes()
            .Where(static t => t.IsClass && !t.IsAbstract && t.Namespace == "LocalExile.Editor.App.ViewModels")
            .ToArray();

        var deadCommands = new List<string>();
        foreach (Type vmType in vmTypes)
        {
            PropertyInfo[] cmdProps = vmType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(static p => typeof(ICommand).IsAssignableFrom(p.PropertyType))
                .ToArray();

            foreach (PropertyInfo prop in cmdProps)
            {
                string name = prop.Name;
                var declRegex = new Regex($@"public\s+ICommand\s+{Regex.Escape(name)}\b");
                var assignRegex = new Regex($@"^\s*{Regex.Escape(name)}\s*=");
                var wordRegex = new Regex($@"\b{Regex.Escape(name)}\b");

                bool referenced = false;
                foreach (string file in appFiles)
                {
                    foreach (string line in File.ReadLines(file))
                    {
                        if (!wordRegex.IsMatch(line))
                        {
                            continue;
                        }

                        if (declRegex.IsMatch(line) || assignRegex.IsMatch(line))
                        {
                            continue;
                        }

                        referenced = true;
                        break;
                    }

                    if (referenced)
                    {
                        break;
                    }
                }

                if (!referenced)
                {
                    deadCommands.Add($"{vmType.Name}.{name}");
                }
            }
        }

        Assert.Empty(deadCommands);
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static void SeedPsgFixture(string workspaceDir, string relativePath)
    {
        var doc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 12, 40],
            Roots: [10u],
            Groups:
            [
                new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(10u, 0u, 0u, [20u]),
                ]),
                new PassiveSkillGraphGroup(200f, 0f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(20u, 0u, 0u, [30u]),
                ]),
                new PassiveSkillGraphGroup(420f, 120f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(30u, 0u, 0u, [40u]),
                ]),
                new PassiveSkillGraphGroup(640f, 120f, 0u, 0u, 0,
                [
                    new PassiveSkillGraphNode(40u, 0u, 0u, []),
                ]),
            ]);

        string fullPath = Path.Combine(workspaceDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, PassiveSkillGraphCodec.Instance.Write(doc));
    }

    private static string LocateRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "LocalExile.Editor.sln")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName ?? string.Empty;
        }

        throw new InvalidOperationException("Could not locate LocalExile.Editor.sln from test base directory.");
    }
}
