using System.Globalization;
using Avalonia;

namespace LocalExile.Editor.App;

public sealed record EditorStartupOptions(
    string? Workspace = null,
    string? Bundles = null,
    string? LiveUrl = null,
    string? LiveTokenFile = null,
    string? LeceUrl = null,
    string? LeceTokenFile = null,
    bool AllowWrites = false,
    bool NoActivate = false,
    string? CaptureTabsDir = null,
    string? ClientExe = null,
    string? ClientWorkdir = null,
    string? ClientArgs = null,
    string? ClientPidFile = null,
    int? LecePort = null,
    string? LeceOverlayDir = null,
    string? ServerDb = null,
    string? ServerRestartScript = null,
    string? ServerRestartWorkdir = null,
    int? ServerGatewayPort = null);

public static class Program
{
    public static EditorStartupOptions StartupOptions { get; private set; } = new();

    public static string? StartupWorkspace => StartupOptions.Workspace;
    public static string? StartupBundles => StartupOptions.Bundles;
    public static string? StartupLiveUrl => StartupOptions.LiveUrl;
    public static string? StartupLiveTokenFile => StartupOptions.LiveTokenFile;
    public static string? StartupLeceUrl => StartupOptions.LeceUrl;
    public static string? StartupLeceTokenFile => StartupOptions.LeceTokenFile;
    public static bool StartupAllowWrites => StartupOptions.AllowWrites;
    public static bool StartupNoActivate => StartupOptions.NoActivate;
    public static string? StartupCaptureTabsDir => StartupOptions.CaptureTabsDir;
    public static string? StartupClientExe => StartupOptions.ClientExe;
    public static string? StartupClientWorkdir => StartupOptions.ClientWorkdir;
    public static string? StartupClientArgs => StartupOptions.ClientArgs;
    public static string? StartupClientPidFile => StartupOptions.ClientPidFile;
    public static int? StartupLecePort => StartupOptions.LecePort;
    public static string? StartupLeceOverlayDir => StartupOptions.LeceOverlayDir;
    public static string? StartupServerDb => StartupOptions.ServerDb;
    public static string? StartupServerRestartScript => StartupOptions.ServerRestartScript;
    public static string? StartupServerRestartWorkdir => StartupOptions.ServerRestartWorkdir;
    public static int? StartupServerGatewayPort => StartupOptions.ServerGatewayPort;

    public static EditorStartupOptions ParseArgs(string[] args)
    {
        string? workspace = null;
        string? bundles = null;
        string? liveUrl = null;
        string? liveTokenFile = null;
        string? leceUrl = null;
        string? leceTokenFile = null;
        bool allowWrites = false;
        bool noActivate = false;
        string? captureTabsDir = null;
        string? clientExe = null;
        string? clientWorkdir = null;
        string? clientArgs = null;
        string? clientPidFile = null;
        int? lecePort = null;
        string? leceOverlayDir = null;
        string? serverDb = null;
        string? serverRestartScript = null;
        string? serverRestartWorkdir = null;
        int? serverGatewayPort = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--workspace" when i + 1 < args.Length:
                    workspace = args[++i];
                    break;
                case "--bundles" when i + 1 < args.Length:
                case "--client-dir" when i + 1 < args.Length:
                    bundles = args[++i];
                    break;
                case "--live-url" when i + 1 < args.Length:
                case "--server-url" when i + 1 < args.Length:
                    liveUrl = args[++i];
                    break;
                case "--live-token-file" when i + 1 < args.Length:
                case "--server-token-file" when i + 1 < args.Length:
                    liveTokenFile = args[++i];
                    break;
                case "--lece-url" when i + 1 < args.Length:
                case "--client-url" when i + 1 < args.Length:
                    leceUrl = args[++i];
                    break;
                case "--lece-token-file" when i + 1 < args.Length:
                case "--client-token-file" when i + 1 < args.Length:
                    leceTokenFile = args[++i];
                    break;
                case "--client-exe" when i + 1 < args.Length:
                    clientExe = args[++i];
                    break;
                case "--client-workdir" when i + 1 < args.Length:
                    clientWorkdir = args[++i];
                    break;
                case "--client-args" when i + 1 < args.Length:
                    clientArgs = args[++i];
                    break;
                case "--client-pid-file" when i + 1 < args.Length:
                    clientPidFile = args[++i];
                    break;
                case "--lece-port" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPort) && parsedPort is > 0 and <= 65535)
                    {
                        lecePort = parsedPort;
                    }
                    break;
                case "--lece-overlay-dir" when i + 1 < args.Length:
                    leceOverlayDir = args[++i];
                    break;
                case "--server-db" when i + 1 < args.Length:
                    serverDb = args[++i];
                    break;
                case "--server-restart-script" when i + 1 < args.Length:
                    serverRestartScript = args[++i];
                    break;
                case "--server-restart-workdir" when i + 1 < args.Length:
                    serverRestartWorkdir = args[++i];
                    break;
                case "--server-gateway-port" when i + 1 < args.Length:
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedGwPort) && parsedGwPort is > 0 and <= 65535)
                    {
                        serverGatewayPort = parsedGwPort;
                    }
                    break;
                case "--allow-writes":
                    allowWrites = true;
                    break;
                case "--read-only":
                    allowWrites = false;
                    break;
                case "--no-activate":
                    noActivate = true;
                    break;
                case "--capture-tabs" when i + 1 < args.Length:
                    captureTabsDir = args[++i];
                    noActivate = true;
                    break;
            }
        }

        return new EditorStartupOptions(
            Workspace: workspace,
            Bundles: bundles,
            LiveUrl: liveUrl,
            LiveTokenFile: liveTokenFile,
            LeceUrl: leceUrl,
            LeceTokenFile: leceTokenFile,
            AllowWrites: allowWrites,
            NoActivate: noActivate,
            CaptureTabsDir: captureTabsDir,
            ClientExe: clientExe,
            ClientWorkdir: clientWorkdir,
            ClientArgs: clientArgs,
            ClientPidFile: clientPidFile,
            LecePort: lecePort,
            LeceOverlayDir: leceOverlayDir,
            ServerDb: serverDb,
            ServerRestartScript: serverRestartScript,
            ServerRestartWorkdir: serverRestartWorkdir,
            ServerGatewayPort: serverGatewayPort);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        StartupOptions = ParseArgs(args);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
