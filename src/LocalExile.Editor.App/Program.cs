using Avalonia;

namespace LocalExile.Editor.App;

public static class Program
{
    public static string? StartupWorkspace { get; private set; }
    public static string? StartupBundles { get; private set; }
    public static bool StartupAllowWrites { get; private set; }
    public static bool StartupNoActivate { get; private set; }
    public static string? StartupCaptureTabsDir { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--workspace" when i + 1 < args.Length:
                    StartupWorkspace = args[++i];
                    break;
                case "--bundles" when i + 1 < args.Length:
                case "--client-dir" when i + 1 < args.Length:
                    StartupBundles = args[++i];
                    break;
                case "--allow-writes":
                    StartupAllowWrites = true;
                    break;
                case "--read-only":
                    StartupAllowWrites = false;
                    break;
                case "--no-activate":
                    StartupNoActivate = true;
                    break;
                case "--capture-tabs" when i + 1 < args.Length:
                    StartupCaptureTabsDir = args[++i];
                    StartupNoActivate = true;
                    break;
            }
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
