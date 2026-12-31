using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;
using LocalExile.Editor.Mcp;

namespace LocalExile.Editor.Cli;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h")
        {
            PrintUsage();
            return 0;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        if (command == "mcp")
        {
            return await LocalExile.Editor.Mcp.Program.Main(rest).ConfigureAwait(false);
        }

        string? workspaceDir = null;
        string? bundlesDir = null;
        bool allowWrites = false;
        bool dryRun = false;
        string? text = null;
        string? find = null;
        string? replace = null;
        string? assetPath = null;

        for (int i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--workspace" when i + 1 < rest.Length:
                    workspaceDir = rest[++i];
                    break;
                case "--bundles" when i + 1 < rest.Length:
                    bundlesDir = rest[++i];
                    break;
                case "--allow-writes":
                    allowWrites = true;
                    break;
                case "--read-only":
                    allowWrites = false;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--text" when i + 1 < rest.Length:
                    text = rest[++i];
                    break;
                case "--find" when i + 1 < rest.Length:
                    find = rest[++i];
                    break;
                case "--replace" when i + 1 < rest.Length:
                    replace = rest[++i];
                    break;
                default:
                    if (!rest[i].StartsWith("--", StringComparison.Ordinal) && assetPath is null)
                    {
                        assetPath = rest[i];
                    }
                    else
                    {
                        Console.Error.WriteLine($"Unknown argument: {rest[i]}");
                        return 2;
                    }
                    break;
            }
        }

        if (command is not ("inspect" or "validate" or "diff" or "patch"))
        {
            Console.Error.WriteLine($"Unknown command '{command}'.");
            PrintUsage();
            return 2;
        }

        if (string.IsNullOrWhiteSpace(assetPath))
        {
            Console.Error.WriteLine($"Missing <asset-path> for '{command}'.");
            return 2;
        }

        workspaceDir ??= Directory.GetCurrentDirectory();

        try
        {
            using var workspace = new EditorWorkspace(workspaceDir, bundlesDir, allowWrites);
            using var assets = new AssetService(workspace);

            switch (command)
            {
                case "inspect":
                {
                    AssetReadResult res = assets.ReadAsset(assetPath);
                    Console.WriteLine(JsonSerializer.Serialize(AssetOperationResult<AssetReadResult>.Success(res), JsonOptions));
                    return 0;
                }

                case "validate":
                {
                    AssetValidateResult res = assets.ValidateAsset(assetPath);
                    Console.WriteLine(JsonSerializer.Serialize(AssetOperationResult<AssetValidateResult>.Success(res), JsonOptions));
                    return res.Valid ? 0 : 1;
                }

                case "diff":
                {
                    SemanticDiff diff = assets.DiffAsset(assetPath, text);
                    Console.WriteLine(JsonSerializer.Serialize(AssetOperationResult<SemanticDiff>.Success(diff), JsonOptions));
                    return 0;
                }

                case "patch":
                {
                    var req = new AssetPatchRequest(Text: text, Find: find, Replace: replace);
                    AssetOperationResult<AssetReadResult> res = assets.PatchAsset(assetPath, req, dryRun);
                    Console.WriteLine(JsonSerializer.Serialize(res, JsonOptions));
                    return res.Ok ? 0 : 1;
                }

                default:
                    Console.Error.WriteLine($"Unknown command '{command}'.");
                    PrintUsage();
                    return 2;
            }
        }
        catch (EditorException ex)
        {
            Console.WriteLine(JsonSerializer.Serialize(AssetOperationResult<object>.Failure(ex.ErrorCode, ex.Message, ex.Diagnostics), JsonOptions));
            return 1;
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            Console.WriteLine(JsonSerializer.Serialize(AssetOperationResult<object>.Failure(EditorErrorCodes.InvalidArgument, ex.Message), JsonOptions));
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine("Usage: le-editor <inspect|validate|diff|patch|mcp> [asset-path] --workspace <dir> [--bundles <dir>] [--read-only | --allow-writes] [--dry-run]");
    }
}
