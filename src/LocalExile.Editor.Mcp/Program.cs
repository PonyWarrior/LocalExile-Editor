using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Mcp;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? workspaceDir = null;
        string? bundlesDir = null;
        string? serverDbPath = null;
        bool allowWrites = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--workspace" when i + 1 < args.Length:
                    workspaceDir = args[++i];
                    break;
                case "--bundles" when i + 1 < args.Length:
                    bundlesDir = args[++i];
                    break;
                case "--server-db" when i + 1 < args.Length:
                    serverDbPath = args[++i];
                    break;
                case "--read-only":
                    allowWrites = false;
                    break;
                case "--allow-writes":
                    allowWrites = true;
                    break;
                case "--help" or "-h":
                    Console.Error.WriteLine("Usage: le-editor-mcp --workspace <dir> [--bundles <dir>] [--server-db <path>] [--read-only | --allow-writes]");
                    return 0;
                default:
                    Console.Error.WriteLine($"Unknown or incomplete argument: {args[i]}");
                    return 2;
            }
        }

        workspaceDir ??= Directory.GetCurrentDirectory();

        using var workspace = new EditorWorkspace(workspaceDir, bundlesDir, allowWrites);
        using var assets = new AssetService(workspace);
        var server = new McpServer(assets, serverDbPath);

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
