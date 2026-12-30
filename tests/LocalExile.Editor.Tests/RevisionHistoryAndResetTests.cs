using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class RevisionHistoryAndResetTests : IDisposable
{
    private readonly string _workspaceDir;

    public RevisionHistoryAndResetTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-rev-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void RevisionHistoryService_RecordListNewestFirstReadAndPruneAt50Cap()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        var history = new RevisionHistoryService(ws);
        const string path = "metadata/passiveskillgraph.psg";

        var recorded = new List<RevisionEntry>();
        for (int i = 1; i <= 55; i++)
        {
            byte[] payload = Encoding.UTF8.GetBytes($"snapshot-payload-{i:D3}");
            recorded.Add(history.RecordSnapshot(path, payload, $"Rev {i}"));
        }

        IReadOnlyList<RevisionEntry> list = history.ListRevisions(path);
        Assert.Equal(50, list.Count);
        Assert.Equal("Rev 55", list[0].Label);
        Assert.Equal("Rev 6", list[^1].Label);

        // Verify exact byte round-trip for newest and oldest retained snapshots.
        Assert.Equal("snapshot-payload-055", Encoding.UTF8.GetString(history.ReadRevision(path, list[0].Id)));
        Assert.Equal("snapshot-payload-006", Encoding.UTF8.GetString(history.ReadRevision(path, list[^1].Id)));

        // Verify pruned oldest snapshots (Rev 1..5) are gone from manifest and disk.
        for (int i = 0; i < 5; i++)
        {
            EditorException ex = Assert.Throws<EditorException>(() => history.ReadRevision(path, recorded[i].Id));
            Assert.Equal(EditorErrorCodes.NotFound, ex.ErrorCode);
        }

        // Reject traversal revision IDs.
        EditorException badId = Assert.Throws<EditorException>(() => history.ReadRevision(path, "../manifest.json"));
        Assert.Equal(EditorErrorCodes.InvalidArgument, badId.ErrorCode);
    }

    [Fact]
    public void RevisionHistoryService_PersistsAcrossFreshInstance_SimulatingEditorRestart()
    {
        const string path = "art/materials/hero.mat";
        byte[] v1 = Encoding.UTF8.GetBytes("{\"version\":1}");
        byte[] v2 = Encoding.UTF8.GetBytes("{\"version\":2}");
        string id1;
        string id2;

        using (var ws1 = new EditorWorkspace(_workspaceDir, allowWrites: true))
        {
            var history1 = new RevisionHistoryService(ws1);
            id1 = history1.RecordSnapshot(path, v1, "Before save").Id;
            id2 = history1.RecordSnapshot(path, v2, "Saved").Id;
        }

        // Fresh EditorWorkspace + RevisionHistoryService instance simulating Editor restart.
        using var ws2 = new EditorWorkspace(_workspaceDir, allowWrites: true);
        var history2 = new RevisionHistoryService(ws2);

        IReadOnlyList<RevisionEntry> revisions = history2.ListRevisions(path);
        Assert.Equal(2, revisions.Count);
        Assert.Equal(id2, revisions[0].Id);
        Assert.Equal("Saved", revisions[0].Label);
        Assert.Equal(id1, revisions[1].Id);
        Assert.Equal("Before save", revisions[1].Label);
        Assert.Equal(v1, history2.ReadRevision(path, id1));
        Assert.Equal(v2, history2.ReadRevision(path, id2));
    }

    [Fact]
    public void EditorWorkspace_ExcludesHistoryDirectoryFromListingSearchAndAccess()
    {
        using var ws = new EditorWorkspace(_workspaceDir, allowWrites: true);
        var history = new RevisionHistoryService(ws);

        ws.WriteAtomic("metadata/sample.txt", Encoding.UTF8.GetBytes("hello"));
        history.RecordSnapshot("metadata/sample.txt", Encoding.UTF8.GetBytes("hello"), "Saved");

        Assert.True(Directory.Exists(Path.Combine(_workspaceDir, EditorWorkspace.HistoryDirectoryName)));

        IReadOnlyList<WorkspaceFileEntry> allFiles = ws.ListFiles(includeStock: false);
        Assert.Single(allFiles);
        Assert.Equal("metadata/sample.txt", allFiles[0].VirtualPath);
        Assert.DoesNotContain(allFiles, f => f.VirtualPath.Contains(EditorWorkspace.HistoryDirectoryName, StringComparison.OrdinalIgnoreCase));

        var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".json", ".bin", ".txt" };
        IReadOnlyList<WorkspaceFileEntry> byExt = ws.ListFilesByExtensions(exts, includeStock: false);
        Assert.Single(byExt);
        Assert.Equal("metadata/sample.txt", byExt[0].VirtualPath);

        IReadOnlyList<WorkspaceSearchHit> hits = ws.Search("manifest", searchContent: false);
        Assert.Empty(hits);

        EditorException ex = Assert.Throws<EditorException>(() => ws.NormalizeVirtualPath(".le-editor-history/manifest.json"));
        Assert.Equal(EditorErrorCodes.PathOutsideWorkspace, ex.ErrorCode);
    }

    [Fact]
    public void ResetToStockDefault_RefusesToDeleteWorkspaceOnlyFileWithoutStock()
    {
        using var archive = new InMemoryGameArchive();
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        var history = new RevisionHistoryService(ws);

        const string newFile = "metadata/custom_only.txt";
        ws.WriteAtomic(newFile, Encoding.UTF8.GetBytes("brand new mod file"));

        Assert.False(history.CanResetToStock(newFile));
        ResetToStockResult res = history.ResetToStockDefault(newFile);

        Assert.False(res.ResetPerformed);
        Assert.False(res.StockExists);
        Assert.True(res.HadWorkspaceOverride);
        Assert.True(ws.WorkspaceFileExists(newFile));
    }

    [Fact]
    public void ResetToDefault_ModifiedPsg_RecordsPreResetSnapshot_ReloadsStock_AndRestoresFromHistoryAfterRestart()
    {
        const string psgPath = "metadata/passiveskillgraph.psg";
        byte[] stockPsgBytes = BuildSamplePsgBytes(nodeIds: [10u, 20u]);

        // Session 1: Modify stock .psg and save.
        using (var archive1 = new InMemoryGameArchive { [psgPath] = stockPsgBytes })
        using (var ws1 = new EditorWorkspace(_workspaceDir, archive1, allowWrites: true))
        using (var assets1 = new AssetService(ws1))
        {
            var graph1 = new GraphViewModel(assets1, static () => { });
            graph1.LoadGraphByPath(psgPath);

            Assert.Equal(2, graph1.Nodes.Count);
            Assert.False(graph1.CanResetToDefault);
            Assert.False(ws1.WorkspaceFileExists(psgPath));

            graph1.NewNodeIdInput = "99";
            graph1.AddNode();
            graph1.SaveToWorkspace();

            Assert.Equal(3, graph1.Nodes.Count);
            Assert.True(ws1.WorkspaceFileExists(psgPath));
            Assert.True(graph1.CanResetToDefault);
            Assert.True(graph1.Revisions.Count >= 1);
        }

        // Session 2 (simulated Editor restart): Reset to Default via MainWindowViewModel, then restore from History.
        using var archive2 = new InMemoryGameArchive { [psgPath] = stockPsgBytes };
        using var ws2 = new EditorWorkspace(_workspaceDir, archive2, allowWrites: true);
        using var assets2 = new AssetService(ws2);
        using var mainVm = new MainWindowViewModel(
            assets2,
            new LiveMcpOptions(ClientUrl: "http://127.0.0.1:29405", SearchDirectory: _workspaceDir, AllowWrites: true));

        mainVm.ActiveSection = EditorWorkspaceSection.GraphsLayouts;
        mainVm.GraphEditor.LoadGraphByPath(psgPath);

        Assert.Equal(3, mainVm.GraphEditor.Nodes.Count);
        Assert.True(mainVm.GraphEditor.CanResetToDefault);
        Assert.True(mainVm.CanResetActiveToDefault);
        Assert.True(mainVm.GraphEditor.Revisions.Count >= 1);

        // Execute Reset to Default from MainWindow top toolbar (delegates to GraphEditor).
        Assert.True(mainVm.ResetActiveToDefaultCommand.CanExecute(null));
        mainVm.ResetActiveToDefaultCommand.Execute(null);

        Assert.False(ws2.WorkspaceFileExists(psgPath));
        Assert.Equal(2, mainVm.GraphEditor.Nodes.Count);
        Assert.DoesNotContain(mainVm.GraphEditor.Nodes, n => n.Id == "99");
        Assert.False(mainVm.GraphEditor.CanResetToDefault);
        Assert.False(mainVm.CanResetActiveToDefault);
        Assert.Contains("restart client", mainVm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Top revision must be the "Before reset to stock" snapshot.
        Assert.NotEmpty(mainVm.GraphEditor.Revisions);
        RevisionEntry preReset = mainVm.GraphEditor.Revisions[0];
        Assert.Equal("Before reset to stock", preReset.Label);

        // Restore the pre-reset snapshot from History -> node 99 returns and workspace override is recreated.
        mainVm.GraphEditor.SelectedRevision = preReset;
        Assert.True(mainVm.GraphEditor.RestoreRevisionCommand.CanExecute(null));
        mainVm.GraphEditor.RestoreRevisionCommand.Execute(null);

        Assert.True(ws2.WorkspaceFileExists(psgPath));
        Assert.Equal(3, mainVm.GraphEditor.Nodes.Count);
        Assert.Contains(mainVm.GraphEditor.Nodes, n => n.Id == "99");
        Assert.True(mainVm.GraphEditor.CanResetToDefault);

        // Now restore an earlier snapshot while a workspace override exists -> verify "Before restore" snapshot is created.
        RevisionEntry? savedRev = mainVm.GraphEditor.Revisions.LastOrDefault();
        Assert.NotNull(savedRev);
        mainVm.GraphEditor.SelectedRevision = savedRev;
        mainVm.GraphEditor.RestoreRevisionCommand.Execute(null);

        Assert.Equal("Before restore", mainVm.GraphEditor.Revisions[0].Label);
    }

    [Fact]
    public void MainWindowViewModel_ResetActiveToDefault_ResetsAssetDocumentTabToStock()
    {
        const string assetPath = "art/notes.txt";
        byte[] stockBytes = Encoding.UTF8.GetBytes("stock-content");

        using var archive = new InMemoryGameArchive { [assetPath] = stockBytes };
        using var ws = new EditorWorkspace(_workspaceDir, archive, allowWrites: true);
        using var assets = new AssetService(ws);
        using var mainVm = new MainWindowViewModel(assets);

        mainVm.OpenAssetTab(assetPath);
        Assert.Equal("stock-content", mainVm.DocumentText);
        Assert.False(mainVm.CanResetActiveToDefault);

        // Edit and save via Document tab.
        mainVm.DocumentText = "modified-content";
        mainVm.StageDocumentEdit();

        Assert.True(ws.WorkspaceFileExists(assetPath));
        Assert.True(mainVm.CanResetActiveToDefault);
        Assert.NotEmpty(assets.Revisions.ListRevisions(assetPath));

        // Reset to Default via MainWindow top toolbar.
        mainVm.ResetActiveToDefaultCommand.Execute(null);

        Assert.False(ws.WorkspaceFileExists(assetPath));
        Assert.Equal("stock-content", mainVm.DocumentText);
        Assert.False(mainVm.CanResetActiveToDefault);
        Assert.Equal("Before reset to stock", assets.Revisions.ListRevisions(assetPath)[0].Label);
    }

    private static byte[] BuildSamplePsgBytes(uint[] nodeIds)
    {
        var nodes = new List<PassiveSkillGraphNode>();
        for (int i = 0; i < nodeIds.Length; i++)
        {
            uint[] conns = i + 1 < nodeIds.Length ? [nodeIds[i + 1]] : [];
            nodes.Add(new PassiveSkillGraphNode(nodeIds[i], 0u, (uint)i, conns));
        }

        var doc = new PassiveSkillGraphDocument(
            Version: 3,
            Kind: 0,
            Orbits: [1, 6, 12, 12, 40],
            Roots: [nodeIds[0]],
            Groups: [new PassiveSkillGraphGroup(0f, 0f, 0u, 0u, 0, nodes)]);

        return PassiveSkillGraphCodec.Instance.Write(doc);
    }

    private sealed class InMemoryGameArchive : IGameArchiveReader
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
                : throw new FileNotFoundException($"File not found in in-memory archive: '{virtualPath}'.");

        public IReadOnlyList<string> ListPaths(string? prefix = null)
        {
            if (string.IsNullOrWhiteSpace(prefix))
            {
                return _files.Keys.ToList();
            }

            string norm = prefix.Replace('\\', '/').TrimStart('/');
            return _files.Keys.Where(k => k.StartsWith(norm, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        public void Dispose()
        {
        }
    }
}
