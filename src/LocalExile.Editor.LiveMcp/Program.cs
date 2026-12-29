using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.LiveMcp;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? clientUrl = null;
        string? clientTokenFile = null;
        string? clientToken = null;
        string? serverUrl = null;
        string? serverTokenFile = null;
        string? serverToken = null;
        string? searchDir = null;
        bool allowWrites = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--client-url" when i + 1 < args.Length:
                    clientUrl = args[++i];
                    break;
                case "--client-token-file" when i + 1 < args.Length:
                    clientTokenFile = args[++i];
                    break;
                case "--client-token" when i + 1 < args.Length:
                    clientToken = args[++i];
                    break;
                case "--server-url" when i + 1 < args.Length:
                    serverUrl = args[++i];
                    break;
                case "--server-token-file" when i + 1 < args.Length:
                    serverTokenFile = args[++i];
                    break;
                case "--server-token" when i + 1 < args.Length:
                    serverToken = args[++i];
                    break;
                case "--search-dir" when i + 1 < args.Length:
                    searchDir = args[++i];
                    break;
                case "--read-only":
                    allowWrites = false;
                    break;
                case "--allow-writes":
                    allowWrites = true;
                    break;
                case "--help" or "-h":
                    Console.Error.WriteLine(
                        "Usage: le-live-mcp [--client-url <loopback-url>] [--client-token-file <path>] " +
                        "[--server-url <loopback-url>] [--server-token-file <path>] [--search-dir <dir>] [--read-only | --allow-writes]");
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
                    return 2;
            }
        }

        LiveEndpointConfig? clientEndpoint;
        LiveEndpointConfig? serverEndpoint;
        try
        {
            var opts = new LiveMcpOptions(
                ClientUrl: clientUrl,
                ClientTokenFile: clientTokenFile,
                ClientToken: clientToken,
                ServerUrl: serverUrl,
                ServerTokenFile: serverTokenFile,
                ServerToken: serverToken,
                SearchDirectory: searchDir,
                AllowWrites: allowWrites);

            clientEndpoint = LiveEndpointDiscovery.ResolveClientEndpoint(opts);
            serverEndpoint = LiveEndpointDiscovery.ResolveServerEndpoint(opts);
        }
        catch (EditorException ex)
        {
            Console.Error.WriteLine($"{ex.ErrorCode}: {ex.Message}");
            return 2;
        }

        using var bridge = new LiveBridgeClient(clientEndpoint, serverEndpoint);
        var server = new LiveMcpServer(bridge, allowWrites);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await server.RunAsync(Console.In, Console.Out, cts.Token).ConfigureAwait(false);
        return 0;
    }
}
