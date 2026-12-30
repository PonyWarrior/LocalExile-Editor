using Avalonia;

namespace LocalExile.Editor.App;

public static class Program
{
    public static string? StartupWorkspace { get; private set; }
    public static string? StartupBundles { get; private set; }
    public static string? StartupLiveUrl { get; private set; }
    public static string? StartupLiveTokenFile { get; private set; }
    public static string? StartupLeceUrl { get; private set; }
    public static string? StartupLeceTokenFile { get; private set; }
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
                case "--live-url" when i + 1 < args.Length:
                case "--server-url" when i + 1 < args.Length:
                    StartupLiveUrl = args[++i];
                    break;
                case "--live-token-file" when i + 1 < args.Length:
                case "--server-token-file" when i + 1 < args.Length:
                    StartupLiveTokenFile = args[++i];
                    break;
                case "--lece-url" when i + 1 < args.Length:
                case "--client-url" when i + 1 < args.Length:
                    StartupLeceUrl = args[++i];
                    break;
                case "--lece-token-file" when i + 1 < args.Length:
                case "--client-token-file" when i + 1 < args.Length:
                    StartupLeceTokenFile = args[++i];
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
