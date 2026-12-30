using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LocalExile.Editor.App.ViewModels;
using LocalExile.Editor.App.Views;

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
            var vm = MainWindowViewModel.CreateDefault(workspaceRoot, Program.StartupBundles, Program.StartupAllowWrites);
            var win = new MainWindow { DataContext = vm };

            if (Program.StartupNoActivate)
            {
                // Off-screen and non-activating so automated checks never steal user focus.
                win.ShowActivated = false;
                win.WindowStartupLocation = WindowStartupLocation.Manual;
                win.Position = new PixelPoint(-32000, -32000);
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
        vm.GraphEditor.FitToView(600, 700);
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
    }
}
