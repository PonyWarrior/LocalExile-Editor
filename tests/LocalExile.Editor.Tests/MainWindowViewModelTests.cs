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
                (EditorWorkspaceSection.AssetDocument, vm.IsAssetDocumentSelected),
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

    [Fact]
    public void OpenAssetTab_DdsRoutesToAssetDocumentAndUpdatesIsActive()
    {
        string ddsRel = "art/2dart/baseclassillustrations/strdex.dds";
        string ddsFull = Path.Combine(_workspaceDir, ddsRel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(ddsFull)!);
        File.WriteAllBytes(ddsFull, BuildMinimalUncompressedDds(2, 2));

        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir);
        WorkspaceTabItem explorerTab = vm.OpenTabs[0];
        Assert.True(explorerTab.IsActive);

        WorkspaceTabItem ddsTab = vm.OpenAssetTab(ddsRel);

        Assert.Equal(WorkspaceTabKind.AssetDocument, ddsTab.Kind);
        Assert.Equal(EditorWorkspaceSection.AssetDocument, vm.ActiveSection);
        Assert.True(vm.IsAssetDocumentSelected);
        Assert.Same(ddsTab, vm.ActiveTab);
        Assert.True(ddsTab.IsActive);
        Assert.False(explorerTab.IsActive);
        Assert.Equal(ddsRel, vm.DocumentVirtualPath);
        Assert.Contains("DDS Texture", vm.DocumentMetadataText);
        Assert.Contains("2×2", vm.DocumentMetadataText);
    }

    [Fact]
    public void OpenAssetTab_Datc64RoutesToDataTableSection()
    {
        string datRel = "data/passiveskills.datc64";
        string datFull = Path.Combine(_workspaceDir, datRel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(datFull)!);
        // Minimal valid DAT64: 0 rows + 8-byte 0xBB separator
        byte[] minimalDat = new byte[12];
        Array.Fill(minimalDat, (byte)0xBB, 4, 8);
        File.WriteAllBytes(datFull, minimalDat);

        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir);
        WorkspaceTabItem explorerTab = vm.OpenTabs[0];

        WorkspaceTabItem datTab = vm.OpenAssetTab(datRel);

        Assert.Equal(WorkspaceTabKind.DataTable, datTab.Kind);
        Assert.Equal(EditorWorkspaceSection.DataSqlite, vm.ActiveSection);
        Assert.True(vm.IsDataSqliteSelected);
        Assert.True(datTab.IsActive);
        Assert.False(explorerTab.IsActive);
        Assert.Contains("passiveskills", vm.DataTableEditor.SqlResultText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SwitchingBetweenAssetDocumentTabs_UpdatesDocumentContentAndIsActive()
    {
        string hlslRel = "shaders/test.hlsl";
        string jsonRel = "config/settings.json";
        Directory.CreateDirectory(Path.Combine(_workspaceDir, "shaders"));
        Directory.CreateDirectory(Path.Combine(_workspaceDir, "config"));
        File.WriteAllText(Path.Combine(_workspaceDir, "shaders", "test.hlsl"), "float4 main() : SV_Target { return 1; }\n");
        File.WriteAllText(Path.Combine(_workspaceDir, "config", "settings.json"), "{\"quality\": \"high\"}\n");

        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir, allowWrites: true);
        WorkspaceTabItem explorerTab = vm.OpenTabs[0];

        WorkspaceTabItem hlslTab = vm.OpenAssetTab(hlslRel);
        Assert.Equal(WorkspaceTabKind.AssetDocument, hlslTab.Kind);
        Assert.Equal(hlslRel, vm.DocumentVirtualPath);
        Assert.Contains("SV_Target", vm.DocumentText);
        Assert.True(hlslTab.IsActive);
        Assert.False(explorerTab.IsActive);

        WorkspaceTabItem jsonTab = vm.OpenAssetTab(jsonRel);
        Assert.Equal(WorkspaceTabKind.AssetDocument, jsonTab.Kind);
        Assert.Equal(jsonRel, vm.DocumentVirtualPath);
        Assert.Contains("\"quality\"", vm.DocumentText);
        Assert.True(jsonTab.IsActive);
        Assert.False(hlslTab.IsActive);

        // Switch back to first AssetDocument tab
        vm.SelectTabCommand.Execute(hlslTab);
        Assert.Equal(EditorWorkspaceSection.AssetDocument, vm.ActiveSection);
        Assert.Equal(hlslRel, vm.DocumentVirtualPath);
        Assert.Contains("SV_Target", vm.DocumentText);
        Assert.True(hlslTab.IsActive);
        Assert.False(jsonTab.IsActive);

        // Clicking Workspace Explorer tab switches back to VFS and highlights it
        vm.SelectTabCommand.Execute(explorerTab);
        Assert.Equal(EditorWorkspaceSection.AssetsVfs, vm.ActiveSection);
        Assert.True(explorerTab.IsActive);
        Assert.False(hlslTab.IsActive);
    }

    [Fact]
    public void ClickingAlreadyActiveTab_AfterLeftRailNavigation_RestoresTabView()
    {
        string hlslRel = "shaders/reselect.hlsl";
        Directory.CreateDirectory(Path.Combine(_workspaceDir, "shaders"));
        File.WriteAllText(Path.Combine(_workspaceDir, "shaders", "reselect.hlsl"), "float4 ps_main() : SV_Target { return 0; }\n");

        using var vm = MainWindowViewModel.CreateDefault(_workspaceDir);
        WorkspaceTabItem tab = vm.OpenAssetTab(hlslRel);
        Assert.Same(tab, vm.ActiveTab);
        Assert.Equal(EditorWorkspaceSection.AssetDocument, vm.ActiveSection);

        // Navigate away via left-rail section button
        vm.SelectSectionCommand.Execute("UndoDiff");
        Assert.Equal(EditorWorkspaceSection.UndoDiff, vm.ActiveSection);

        // Clicking the already-ActiveTab again must restore its view
        vm.SelectTabCommand.Execute(tab);
        Assert.Equal(EditorWorkspaceSection.AssetDocument, vm.ActiveSection);
        Assert.Equal(hlslRel, vm.DocumentVirtualPath);
        Assert.True(tab.IsActive);

        // Same via OpenAssetTab when tab is already open and active
        vm.SelectSectionCommand.Execute("McpStatus");
        Assert.Equal(EditorWorkspaceSection.McpStatus, vm.ActiveSection);
        WorkspaceTabItem sameTab = vm.OpenAssetTab(hlslRel);
        Assert.Same(tab, sameTab);
        Assert.Equal(EditorWorkspaceSection.AssetDocument, vm.ActiveSection);
        Assert.True(tab.IsActive);
    }

    private static byte[] BuildMinimalUncompressedDds(uint width, uint height)
    {
        byte[] dds = new byte[128 + (int)(width * height * 4)];
        BitConverter.GetBytes(0x20534444u).CopyTo(dds, 0);  // "DDS "
        BitConverter.GetBytes(124u).CopyTo(dds, 4);         // dwSize
        BitConverter.GetBytes(0x00021007u).CopyTo(dds, 8);  // dwFlags
        BitConverter.GetBytes(height).CopyTo(dds, 12);
        BitConverter.GetBytes(width).CopyTo(dds, 16);
        BitConverter.GetBytes(width * 4).CopyTo(dds, 20);   // pitch
        BitConverter.GetBytes(1u).CopyTo(dds, 28);          // mipCount
        BitConverter.GetBytes(32u).CopyTo(dds, 76);         // ddspf.dwSize
        BitConverter.GetBytes(0x41u).CopyTo(dds, 80);       // DDPF_RGB | DDPF_ALPHAPIXELS
        BitConverter.GetBytes(32u).CopyTo(dds, 88);         // dwRGBBitCount
        BitConverter.GetBytes(0x00FF0000u).CopyTo(dds, 92); // R mask
        BitConverter.GetBytes(0x0000FF00u).CopyTo(dds, 96); // G mask
        BitConverter.GetBytes(0x000000FFu).CopyTo(dds, 100);// B mask
        BitConverter.GetBytes(0xFF000000u).CopyTo(dds, 104);// A mask
        BitConverter.GetBytes(0x1000u).CopyTo(dds, 108);    // DDSCAPS_TEXTURE
        return dds;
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
