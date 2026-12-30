using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.LiveMcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class OperateUxOverhaulTests : IDisposable
{
    private readonly string _workspaceDir;

    public OperateUxOverhaulTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-ux-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
        SeedWorkspace(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void MainWindow_NavRailToggle_AndCloseActiveTab_WorkCorrectly()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);

        Assert.False(vm.IsNavRailCollapsed);
        Assert.True(vm.IsNavRailExpanded);
        Assert.Equal("Hide workspace sidebar", vm.NavRailToggleTooltip);

        vm.ToggleNavRailCommand.Execute(null);
        Assert.True(vm.IsNavRailCollapsed);
        Assert.False(vm.IsNavRailExpanded);
        Assert.Equal("Show workspace sidebar", vm.NavRailToggleTooltip);

        vm.ToggleNavRailCommand.Execute(null);
        Assert.False(vm.IsNavRailCollapsed);

        // Explorer tab cannot be closed
        vm.CloseActiveTabCommand.Execute(null);
        Assert.Single(vm.OpenTabs);

        // Open a document tab, then close via CloseActiveTabCommand
        WorkspaceTabItem docTab = vm.OpenAssetTab("notes/readme.txt");
        Assert.Equal(2, vm.OpenTabs.Count);
        Assert.Same(docTab, vm.ActiveTab);

        vm.CloseActiveTabCommand.Execute(null);
        Assert.Single(vm.OpenTabs);
        Assert.Equal(EditorWorkspaceSection.AssetsVfs, vm.ActiveSection);
    }

    [Fact]
    public void MainWindow_OpenDocumentTab_TracksDirtyIndicatorOnEditAndClearsOnSave()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);

        WorkspaceTabItem docTab = vm.OpenAssetTab("notes/readme.txt");
        Assert.False(docTab.IsDirty);

        vm.DocumentText = "Updated content for UX dirty check";
        Assert.True(docTab.IsDirty);

        vm.StageDocumentEditCommand.Execute(null);
        Assert.False(docTab.IsDirty);
        Assert.False(vm.HasStagedChanges); // PatchAsset commits directly in write mode
    }

    [Fact]
    public void MainWindow_LiveStatusPill_AndPrimarySaveLabel_ReflectOfflineVsLiveConfigured()
    {
        using var offlineVm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        Assert.Equal("Offline", offlineVm.LiveConnectionLabel);
        Assert.Equal("Save", offlineVm.PrimarySaveLabel);
        Assert.Equal("Client tooltip only", offlineVm.GraphEditor.PassiveSyncStatusLabel);

        var liveOpts = new LiveMcpOptions(
            ClientUrl: "http://127.0.0.1:45123",
            AllowWrites: true,
            SearchDirectory: _workspaceDir);
        string fakeDb = Path.Combine(_workspaceDir, "server_game.db");
        File.WriteAllBytes(fakeDb, []);

        using var liveVm = MainWindowViewModel.CreateDefault(
            _workspaceDir,
            allowWrites: true,
            liveOptions: liveOpts,
            serverDbPath: fakeDb);

        Assert.Equal("Live Ready", liveVm.LiveConnectionLabel);
        Assert.Equal("Save & Reload", liveVm.PrimarySaveLabel);
        Assert.Equal("Save & Hot Reload", liveVm.GraphEditor.PrimarySaveLabel);
        Assert.Equal("Synced with server DB", liveVm.GraphEditor.PassiveSyncStatusLabel);
    }

    [Fact]
    public void GraphViewModel_PanelCollapseToggles_UpdateExpandedFlagsAndTooltips()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        GraphViewModel graph = vm.GraphEditor;

        Assert.True(graph.IsAssetListExpanded);
        Assert.True(graph.IsInspectorExpanded);

        graph.ToggleAssetListCommand.Execute(null);
        Assert.True(graph.IsAssetListCollapsed);
        Assert.False(graph.IsAssetListExpanded);
        Assert.Equal("Show graph list", graph.AssetListToggleTooltip);

        graph.ToggleInspectorCommand.Execute(null);
        Assert.True(graph.IsInspectorCollapsed);
        Assert.False(graph.IsInspectorExpanded);
        Assert.Equal("Show node inspector", graph.InspectorToggleTooltip);
    }

    [Fact]
    public void GraphViewModel_ContextMenuAndInspectorConnections_AddConnectDisconnectAndDelete()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        GraphViewModel graph = vm.GraphEditor;
        graph.LoadGraphByPath("metadata/passiveskillgraph.psg");

        Assert.Equal(2, graph.Nodes.Count);
        Assert.True(graph.SelectNode("10"));
        Assert.Single(graph.SelectedNodeConnections);
        Assert.Equal("20", graph.SelectedNodeConnections[0].NodeId);

        // Right-click canvas -> Add Node Here
        graph.NewNodeIdInput = "30";
        graph.PrepareContextMenu(null, 240.0, 120.0);
        graph.AddNodeAtContextCommand.Execute(null);
        Assert.Equal(3, graph.Nodes.Count);

        // Select node 10, right-click node 30 -> Connect to Selected
        Assert.True(graph.SelectNode("10"));
        GraphNodeViewModel node30 = graph.Nodes.First(n => n.Id == "30");
        graph.PrepareContextMenu(node30, node30.X, node30.Y);
        Assert.True(graph.CanConnectContextToSelected);
        Assert.False(graph.CanDisconnectContextFromSelected);

        graph.ConnectContextToSelectedCommand.Execute(null);
        Assert.Equal(2, graph.SelectedNodeConnections.Count);

        // Disconnect via Inspector Connections list button
        ConnectedNodeItem conn30 = graph.SelectedNodeConnections.First(c => c.NodeId == "30");
        conn30.DisconnectCommand.Execute(null);
        Assert.Single(graph.SelectedNodeConnections);

        // Reconnect via Inspector searchable picker ("30 — Node #30" format)
        graph.ConnectSearchQuery = "30";
        Assert.Contains(graph.FilteredConnectTargets, s => s.StartsWith("30", StringComparison.Ordinal));
        graph.ConnectTargetNodeIdInput = graph.FilteredConnectTargets[0];
        graph.ConnectSelectedNodeCommand.Execute(null);
        Assert.Equal(2, graph.SelectedNodeConnections.Count);

        // Right-click node 30 -> Delete Node
        node30 = graph.Nodes.First(n => n.Id == "30");
        graph.PrepareContextMenu(node30, node30.X, node30.Y);
        graph.DeleteContextNodeCommand.Execute(null);
        Assert.Equal(2, graph.Nodes.Count);
    }

    private static void SeedWorkspace(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "notes"));
        File.WriteAllText(Path.Combine(root, "notes", "readme.txt"), "Initial document text");

        Directory.CreateDirectory(Path.Combine(root, "metadata"));
        var doc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 12, 40],
            Roots: [10],
            Groups:
            [
                new PassiveSkillGraphGroup(
                    0f,
                    0f,
                    0u,
                    0u,
                    0,
                    [
                        new PassiveSkillGraphNode(10, 0u, 0u, [20]),
                        new PassiveSkillGraphNode(20, 1u, 0u, [10]),
                    ]),
            ]);
        byte[] psgBytes = PassiveSkillGraphCodec.Instance.Write(doc);
        File.WriteAllBytes(Path.Combine(root, "metadata", "passiveskillgraph.psg"), psgBytes);
    }
}
