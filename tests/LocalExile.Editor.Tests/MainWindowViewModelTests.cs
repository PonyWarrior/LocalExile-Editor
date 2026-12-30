using System.Xml.Linq;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.LiveMcp;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LocalExile.Editor.Tests;

public sealed class MainWindowViewModelTests : IDisposable
{
    private readonly string _workspaceDir;

    public MainWindowViewModelTests()
    {
        _workspaceDir = Path.Combine(Path.GetTempPath(), "le-editor-vm-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspaceDir);
        SeedWorkspace(_workspaceDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_workspaceDir))
        {
            try { Directory.Delete(_workspaceDir, recursive: true); } catch { /* ignore */ }
        }
    }

    [Fact]
    public void WorkspaceSwitching_UpdatesActiveSectionAndVisibilityFlags()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir);

        Assert.Equal(EditorWorkspaceSection.AssetsVfs, vm.ActiveSection);
        Assert.True(vm.IsAssetsVfsSelected);
        Assert.False(vm.IsDataSqliteSelected);

        vm.SelectSectionCommand.Execute("DataSqlite");
        Assert.Equal(EditorWorkspaceSection.DataSqlite, vm.ActiveSection);
        Assert.True(vm.IsDataSqliteSelected);
        Assert.False(vm.IsAssetsVfsSelected);

        vm.SelectSectionCommand.Execute(EditorWorkspaceSection.GraphsLayouts);
        Assert.True(vm.IsGraphsLayoutsSelected);

        vm.SelectSectionCommand.Execute("ObjectsGeal");
        Assert.True(vm.IsObjectsGealSelected);

        vm.SelectSectionCommand.Execute("ShaderEnv");
        Assert.True(vm.IsShaderEnvSelected);

        vm.SelectSectionCommand.Execute("UndoDiff");
        Assert.True(vm.IsUndoDiffSelected);

        vm.SelectSectionCommand.Execute("LiveInspector");
        Assert.True(vm.IsLiveInspectorSelected);

        vm.SelectSectionCommand.Execute("McpStatus");
        Assert.True(vm.IsMcpStatusSelected);
        Assert.Equal(41, vm.OfflineToolCount);
        Assert.Equal(15, vm.LiveToolCount);
        Assert.Equal(4, vm.ExternalTools.Count);
        Assert.Contains("le-editor-mcp", vm.OfflineMcpCommand);
        Assert.Contains("le-live-mcp", vm.LiveMcpCommand);
    }

    [Fact]
    public void AssetSearchPreviewAndSqliteBrowser_WorkHeadlessly()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir);

        // Initial load has all seeded assets
        Assert.True(vm.AssetEntries.Count >= 4);

        // Search filter narrows results
        vm.SearchQuery = "hud";
        Assert.Single(vm.AssetEntries);
        Assert.Equal("hud.ui", vm.AssetEntries[0].VirtualPath);

        // Selecting asset loads preview and validates cleanly
        vm.SelectedAsset = vm.AssetEntries[0];
        Assert.Contains("HudRoot", vm.AssetPreviewText);
        vm.ValidateSelectedAssetCommand.Execute(null);
        Assert.StartsWith("VALID", vm.ValidationSummary);

        // Graph inspector lists .ui, .dgr, .psg
        Assert.True(vm.GraphAssets.Count >= 3);
        vm.SelectedGraphAsset = vm.GraphAssets.First(a => a.VirtualPath == "tree.psg");
        Assert.Contains("totalNodes", vm.GraphInspectionText);

        // SQLite browser auto-loaded world.db and runs queries
        Assert.Contains("world.db", vm.SqliteDatabases);
        Assert.Single(vm.SqliteTables);
        Assert.Equal("items", vm.SqliteTables[0].Name);
        Assert.Contains("Chaos Orb", vm.SqlQueryResultText);

        // Objects/GEAL panel inspects .ao + validates GEAL
        Assert.Contains(vm.ObjectAssets, a => a.VirtualPath == "hero.ao");
        vm.SelectedObjectAsset = vm.ObjectAssets.First(a => a.VirtualPath == "hero.ao");
        Assert.Contains("effectiveDocument", vm.ObjectInspectionText);
        vm.ValidateSelectedGealCommand.Execute(null);
        Assert.StartsWith("GEAL VALID", vm.GealValidationSummary);

        // Shader/Env panel inspects .env and .mat
        Assert.Contains(vm.ShaderEnvAssets, a => a.VirtualPath == "zone.env");
        vm.SelectedShaderEnvAsset = vm.ShaderEnvAssets.First(a => a.VirtualPath == "zone.env");
        Assert.Contains("fog", vm.ShaderEnvInspectionText);
    }

    [Fact]
    public void Phase3Panels_EnvPatchAndUndoRedoDiffUpdateLive()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);

        vm.SelectedShaderEnvAsset = vm.ShaderEnvAssets.First(a => a.VirtualPath == "zone.env");
        vm.EnvPatchJsonPath = "fog.density";
        vm.EnvPatchValue = "0.55";
        vm.PatchSelectedEnvCommand.Execute(null);

        Assert.Equal(1, vm.UndoCount);
        Assert.Equal(0, vm.RedoCount);
        Assert.Single(vm.TransactionHistory);

        vm.UndoCommand.Execute(null);
        Assert.Equal(0, vm.UndoCount);
        Assert.Equal(1, vm.RedoCount);

        vm.RedoCommand.Execute(null);
        Assert.Equal(1, vm.UndoCount);
        Assert.Equal(0, vm.RedoCount);
    }

    [Fact]
    public async Task RefreshLiveStatusAsync_ReportsConnectedAgainstMockLoopbackServers()
    {
        using var mockClient = new MockLoopbackLiveServer("vm-client-token-0123456789abcdef0123");
        using var mockServer = new MockLoopbackLiveServer("vm-server-token-fedcba9876543210fedc");

        using var workspace = new EditorWorkspace(_workspaceDir, allowWrites: false);
        using var assets = new AssetService(workspace);
        var liveOpts = new LiveMcpOptions(
            ClientUrl: mockClient.BaseUrl,
            ClientToken: mockClient.BearerToken,
            ServerUrl: mockServer.BaseUrl,
            ServerToken: mockServer.BearerToken);

        using var vm = new MainWindowViewModel(assets, liveOpts);

        await vm.RefreshLiveStatusAsync();

        Assert.StartsWith("Connected", vm.ClientConnectionStatus);
        Assert.StartsWith("Connected", vm.ServerConnectionStatus);
        Assert.Contains("0.12.0", vm.LiveStatusDetails);
        Assert.Contains("4242", vm.LiveStatusDetails);
    }

    [Fact]
    public void AllWorkspaceSections_HaveExactlyOneSelectedFlag()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir);

        foreach (EditorWorkspaceSection section in Enum.GetValues<EditorWorkspaceSection>())
        {
            vm.ActiveSection = section;

            (EditorWorkspaceSection Section, bool Selected)[] flags =
            [
                (EditorWorkspaceSection.AssetsVfs, vm.IsAssetsVfsSelected),
                (EditorWorkspaceSection.DataSqlite, vm.IsDataSqliteSelected),
                (EditorWorkspaceSection.GraphsLayouts, vm.IsGraphsLayoutsSelected),
                (EditorWorkspaceSection.ObjectsGeal, vm.IsObjectsGealSelected),
                (EditorWorkspaceSection.ShaderEnv, vm.IsShaderEnvSelected),
                (EditorWorkspaceSection.UndoDiff, vm.IsUndoDiffSelected),
                (EditorWorkspaceSection.LiveInspector, vm.IsLiveInspectorSelected),
                (EditorWorkspaceSection.McpStatus, vm.IsMcpStatusSelected),
            ];

            Assert.Single(flags, f => f.Selected);
            Assert.True(flags.Single(f => f.Section == section).Selected);
        }
    }

    [Fact]
    public void MainWindowAxaml_ChildViewsDoNotCombineIsVisibleAndDataContext()
    {
        string? repoRoot = FindRepoRoot();
        Assert.NotNull(repoRoot);

        string axamlPath = Path.Combine(repoRoot!, "src", "LocalExile.Editor.App", "Views", "MainWindow.axaml");
        XDocument doc = XDocument.Load(axamlPath);
        XNamespace viewsNs = "clr-namespace:LocalExile.Editor.App.Views";

        string[] expectedViews =
        [
            "DataTableEditorView",
            "GraphEditorView",
            "StructuredAssetInspectorView",
            "LiveBridgePanelView",
        ];

        foreach (string viewName in expectedViews)
        {
            XElement? element = doc.Descendants(viewsNs + viewName).SingleOrDefault();
            Assert.NotNull(element);
            Assert.NotNull(element!.Attribute("DataContext"));
            Assert.Null(element.Attribute("IsVisible"));
            Assert.NotNull(element.Parent?.Attribute("IsVisible"));
        }
    }

    [Fact]
    public void InitialLoad_AutoSelectsFirstAssetsAndShowsEmptyHints()
    {
        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir);

        Assert.NotNull(vm.SelectedAsset);
        Assert.NotNull(vm.GraphEditor.SelectedGraphAsset);
        Assert.NotNull(vm.StructuredInspector.SelectedAsset);
        Assert.NotNull(vm.SelectedShaderEnvAsset);
        Assert.NotNull(vm.SelectedObjectAsset);
        Assert.True(vm.HasNoTransactions);
        Assert.Contains("Make an edit in any tab", vm.UnifiedDiffText);

        string emptyDir = Path.Combine(Path.GetTempPath(), "le-editor-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyDir);
        try
        {
            using var emptyVm = MainWindowViewModel.CreateDefault(emptyDir);
            Assert.True(emptyVm.DataTableEditor.HasNoDatabases);
            Assert.Contains(".db", emptyVm.DataTableEditor.SqlResultText);
            Assert.Contains(".datc64", emptyVm.DataTableEditor.SqlResultText);
        }
        finally
        {
            try { Directory.Delete(emptyDir, recursive: true); } catch { /* ignore */ }
        }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "LocalExile.Editor.App", "Views", "MainWindow.axaml")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        return null;
    }

    private static void SeedWorkspace(string dir)
    {
        File.WriteAllBytes(Path.Combine(dir, "tree.psg"), EditorCoreTests.BuildSamplePsg());
        File.WriteAllBytes(Path.Combine(dir, "hud.ui"), AssetTextEncoding.EncodeUtf16LeCrlf("<LAYOUT>\nbegin Standard::Frame\n\tid = \"HudRoot\";\n\twidth = 320;\nend\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "zone.dgr"), AssetTextEncoding.EncodeUtf16LeCrlf("version 19\nSize: 4 4\nNodes: 2\nEdges: 1\n0 0 1 0 \"start\"\n1 1 0 \"end\"\n0 1 0 0\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "hero.ao"), AssetTextEncoding.EncodeUtf16LeCrlf("version 2\nBase\n{\n\tlife = 100\n}\nGEAL\n{\n\ton_hit = {\n\t\tplay_effect(\"spark\");\n\t}\n}\n", includeBom: true));
        File.WriteAllBytes(Path.Combine(dir, "zone.env"), AssetTextEncoding.EncodeUtf16LeCrlf("{\"fog\": {\"density\": 0.1}}\n", includeBom: true));

        string dbPath = Path.Combine(dir, "world.db");
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT); INSERT INTO items VALUES (1, 'Chaos Orb');";
        cmd.ExecuteNonQuery();
    }
}
