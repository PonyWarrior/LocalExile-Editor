using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.App.Views;
using LocalExile.Editor.LiveMcp;

namespace LocalExile.Editor.App;

public sealed partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            string workspaceRoot = Program.StartupWorkspace ?? Directory.GetCurrentDirectory();
            var liveOptions = new LiveMcpOptions(
                ClientUrl: Program.StartupLeceUrl,
                ClientTokenFile: Program.StartupLeceTokenFile,
                ServerUrl: Program.StartupLiveUrl,
                ServerTokenFile: Program.StartupLiveTokenFile,
                SearchDirectory: workspaceRoot,
                AllowWrites: Program.StartupAllowWrites);

            ClientRestartConfig? clientRestartConfig = !string.IsNullOrWhiteSpace(Program.StartupClientExe)
                ? new ClientRestartConfig(
                    ClientExePath: Program.StartupClientExe!,
                    WorkingDirectory: Program.StartupClientWorkdir,
                    Arguments: Program.StartupClientArgs,
                    PidFilePath: Program.StartupClientPidFile,
                    LecePort: Program.StartupLecePort,
                    LeceOverlayDir: Program.StartupLeceOverlayDir ?? workspaceRoot)
                : null;

            ServerRestartConfig? serverRestartConfig = !string.IsNullOrWhiteSpace(Program.StartupServerRestartScript)
                ? new ServerRestartConfig(
                    RestartScriptPath: Program.StartupServerRestartScript!,
                    WorkingDirectory: Program.StartupServerRestartWorkdir,
                    GatewayPort: Program.StartupServerGatewayPort)
                : null;

            var vm = MainWindowViewModel.CreateDefault(
                workspaceRoot,
                Program.StartupBundles,
                Program.StartupAllowWrites,
                liveOptions,
                clientRestartConfig,
                serverDbPath: Program.StartupServerDb,
                serverRestartConfig: serverRestartConfig);
            var win = new MainWindow { DataContext = vm };

            if (Program.StartupNoActivate)
            {
                // Off-screen and non-activating so automated checks never steal user focus.
                win.ShowActivated = false;
                win.WindowStartupLocation = WindowStartupLocation.Manual;
                win.Position = new PixelPoint(-32000, -32000);
            }

            if (string.IsNullOrWhiteSpace(Program.StartupCaptureTabsDir) && vm.LiveBridge.HasConfiguredEndpoints)
            {
                win.Opened += async (_, _) =>
                {
                    try
                    {
                        await vm.LiveBridge.ConnectAsync();
                    }
                    catch
                    {
                        // LiveBridge.ConnectAsync already surfaces errors in StatusMessage/LiveDetailsText.
                    }
                };
            }

            if (!string.IsNullOrWhiteSpace(Program.StartupCaptureTabsDir))
            {
                string outDir = Program.StartupCaptureTabsDir!;
                win.ShowInTaskbar = false;
                win.Opened += async (_, _) =>
                {
                    int exitCode = 0;
                    try
                    {
                        await CaptureAllTabsAsync(win, vm, outDir);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Tab capture failed: {ex}");
                        exitCode = 1;
                    }
                    finally
                    {
                        desktop.Shutdown(exitCode);
                    }
                };
            }

            win.Closed += (_, _) => vm.Dispose();
            desktop.MainWindow = win;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task CaptureAllTabsAsync(Window win, MainWindowViewModel vm, string outDir)
    {
        Directory.CreateDirectory(outDir);
        int width = Math.Max(1024, (int)Math.Round(win.Width));
        int height = Math.Max(640, (int)Math.Round(win.Height));

        async Task RenderShotAsync(string fileName)
        {
            win.Measure(new Size(width, height));
            win.Arrange(new Rect(0, 0, width, height));
            win.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            await Task.Delay(120);
            win.UpdateLayout();

            using var rtb = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
            rtb.Render(win);
            rtb.Save(Path.Combine(outDir, fileName), PngBitmapEncoderOptions.Default);
        }

        await RenderShotAsync("01-workspace-explorer-initial.png");

        vm.ExtensionFilter = ".dds";
        await RenderShotAsync("02-workspace-explorer-dds.png");

        vm.ExtensionFilter = ".ot";
        await RenderShotAsync("03-workspace-explorer-ot.png");

        vm.ExtensionFilter = ".header";
        await RenderShotAsync("04-workspace-explorer-header.png");

        vm.ExtensionFilter = string.Empty;
        vm.ActiveSection = EditorWorkspaceSection.DataSqlite;
        await RenderShotAsync("05-data-sqlite-tables.png");

        vm.ActiveSection = EditorWorkspaceSection.GraphsLayouts;
        vm.GraphEditor.ActiveExtensionFilter = ".mat";
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        vm.GraphEditor.FitToCurrentViewport();
        await RenderShotAsync("06-graph-editor.png");

        vm.ActiveSection = EditorWorkspaceSection.ObjectsGeal;
        await RenderShotAsync("07-structured-asset-inspector.png");

        vm.ActiveSection = EditorWorkspaceSection.ShaderEnv;
        await RenderShotAsync("08-shaders-materials-env.png");

        vm.ActiveSection = EditorWorkspaceSection.UndoDiff;
        await RenderShotAsync("09-undo-diff.png");

        vm.ActiveSection = EditorWorkspaceSection.LiveInspector;
        await RenderShotAsync("10-live-bridge.png");

        vm.ActiveSection = EditorWorkspaceSection.McpStatus;
        await RenderShotAsync("11-mcp-tools.png");

        // 12. Passive Skill Tree (full fitted view)
        vm.OpenPassiveTrees();
        if (vm.GraphEditor.GraphAssets.Any(a => string.Equals(a.VirtualPath, "metadata/passiveskillgraph.psg", StringComparison.OrdinalIgnoreCase)))
        {
            vm.GraphEditor.LoadGraphByPath("metadata/passiveskillgraph.psg");
        }
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        vm.GraphEditor.FitToCurrentViewport(padding: 36.0);
        await RenderShotAsync("12-passive-tree-full.png");

        // 13. Passive Skill Tree (zoomed onto a notable/keystone cluster with labels visible)
        GraphNodeViewModel? focusNode = vm.GraphEditor.Nodes.FirstOrDefault(n =>
                string.Equals(n.Kind, "psg_keystone", StringComparison.OrdinalIgnoreCase) && !n.Label.StartsWith("Node #", StringComparison.Ordinal))
            ?? vm.GraphEditor.Nodes.FirstOrDefault(n =>
                string.Equals(n.Kind, "psg_notable", StringComparison.OrdinalIgnoreCase) && !n.Label.StartsWith("Node #", StringComparison.Ordinal))
            ?? vm.GraphEditor.Nodes.FirstOrDefault();
        if (focusNode is not null)
        {
            vm.GraphEditor.SearchNodes(focusNode.Label);
            vm.GraphEditor.CenterOnNode(focusNode, targetZoom: 0.34);
        }
        await RenderShotAsync("13-passive-tree-zoomed.png");

        // 14. Atlas Skill Tree (full fitted view)
        var atlasAsset = vm.GraphEditor.GraphAssets.FirstOrDefault(a =>
                string.Equals(a.VirtualPath, "metadata/atlasskillgraphs/atlasskillgraph.psg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(a.VirtualPath, "metadata/atlasskillgraph.psg", StringComparison.OrdinalIgnoreCase)
                || a.VirtualPath.EndsWith("/atlasskillgraph.psg", StringComparison.OrdinalIgnoreCase));
        if (atlasAsset is not null)
        {
            vm.GraphEditor.LoadGraphByPath(atlasAsset.VirtualPath);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            vm.GraphEditor.FitToCurrentViewport(padding: 36.0);
        }
        await RenderShotAsync("14-atlas-tree-full.png");

        // 15. Dungeon Room Graph (.dgr, fitted spatial view)
        vm.ActiveSection = EditorWorkspaceSection.GraphsLayouts;
        vm.GraphEditor.ActiveExtensionFilter = ".dgr";
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        var dgrAsset = vm.GraphEditor.GraphAssets.FirstOrDefault(a =>
                string.Equals(a.VirtualPath, "metadata/terrain/act1/area3a/graphs/fetid_1.dgr", StringComparison.OrdinalIgnoreCase))
            ?? vm.GraphEditor.GraphAssets.FirstOrDefault();
        if (dgrAsset is not null)
        {
            vm.GraphEditor.LoadGraphByPath(dgrAsset.VirtualPath);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            vm.GraphEditor.FitToCurrentViewport(padding: 40.0);
        }
        await RenderShotAsync("15-dgr-graph.png");

        // 16. Terrain Tile Graph (.tgr, fitted spatial view)
        vm.GraphEditor.ActiveExtensionFilter = ".tgr";
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        var tgrAsset = vm.GraphEditor.GraphAssets.FirstOrDefault();
        if (tgrAsset is not null)
        {
            vm.GraphEditor.LoadGraphByPath(tgrAsset.VirtualPath);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            vm.GraphEditor.FitToCurrentViewport(padding: 40.0);
        }
        await RenderShotAsync("16-tgr-graph.png");

        // 17. Full-Pane Asset Document Tab (.dds texture opened in dedicated tab)
        vm.ExtensionFilter = ".dds";
        vm.SearchQuery = "baseclassillustrations/strdex.dds";
        string? ddsTarget = vm.AssetEntries.FirstOrDefault(a =>
            string.Equals(a.VirtualPath, "art/2dart/baseclassillustrations/strdex.dds", StringComparison.OrdinalIgnoreCase))?.VirtualPath;
        if (string.IsNullOrWhiteSpace(ddsTarget))
        {
            vm.SearchQuery = string.Empty;
            ddsTarget = vm.AssetEntries.FirstOrDefault(a => a.VirtualPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))?.VirtualPath;
        }
        if (!string.IsNullOrWhiteSpace(ddsTarget))
        {
            vm.OpenAssetTab(ddsTarget);
        }
        await RenderShotAsync("17-asset-doc-dds.png");

        // 18 & 19. PNG image in VFS preview pane and full-pane Asset Document tab
        vm.ActiveSection = EditorWorkspaceSection.AssetsVfs;
        vm.ExtensionFilter = ".png";
        vm.SearchQuery = "atlas_fog_noise.png";
        var pngEntry = vm.AssetEntries.FirstOrDefault(a =>
            string.Equals(a.VirtualPath, "art/2dart/lookup/atlas_fog_noise.png", StringComparison.OrdinalIgnoreCase));
        if (pngEntry is null)
        {
            vm.SearchQuery = string.Empty;
            pngEntry = vm.AssetEntries.FirstOrDefault(a => a.VirtualPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase));
        }

        if (pngEntry is not null)
        {
            vm.SelectedAsset = pngEntry;
            await RenderShotAsync("18-vfs-preview-png.png");

            vm.OpenAssetTab(pngEntry.VirtualPath);
            await RenderShotAsync("19-asset-doc-png.png");
        }
    }
}
