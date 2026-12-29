using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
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
            win.Closed += (_, _) => vm.Dispose();
            desktop.MainWindow = win;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
