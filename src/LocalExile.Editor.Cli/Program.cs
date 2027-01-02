using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Services;
using LocalExile.Editor.Core.Workspace;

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

    private sealed class ParsedArgs
    {
        public List<string> Positionals { get; } = [];
        public Dictionary<string, string> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? GetOption(params string[] names)
        {
            foreach (string name in names)
            {
                if (Options.TryGetValue(name, out string? value))
                {
                    return value;
                }
            }

            return null;
        }

        public bool HasFlag(params string[] names)
        {
            foreach (string name in names)
            {
                if (Flags.Contains(name))
                {
                    return true;
                }
            }

            return false;
        }

        public string RequireOption(string primaryName, params string[] aliases)
        {
            string? val = GetOption([primaryName, .. aliases]);
            if (val is null)
            {
                throw new CliUsageException($"Missing required option '--{primaryName}'.");
            }

            return val;
        }

        public int? GetInt(params string[] names)
        {
            string? s = GetOption(names);
            if (s is null)
            {
                return null;
            }

            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
            {
                return v;
            }

            throw new CliUsageException($"Invalid integer value '{s}' for '--{names[0]}'.");
        }

        public int RequireInt(string primaryName, params string[] aliases)
            => GetInt([primaryName, .. aliases])
                ?? throw new CliUsageException($"Missing required integer option '--{primaryName}'.");

        public uint? GetUInt(params string[] names)
        {
            string? s = GetOption(names);
            if (s is null)
            {
                return null;
            }

            if (uint.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint v))
            {
                return v;
            }

            throw new CliUsageException($"Invalid unsigned integer value '{s}' for '--{names[0]}'.");
        }

        public float? GetFloat(params string[] names)
        {
            string? s = GetOption(names);
            if (s is null)
            {
                return null;
            }

            if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
            {
                return v;
            }

            throw new CliUsageException($"Invalid numeric value '{s}' for '--{names[0]}'.");
        }

        public double? GetDouble(params string[] names)
        {
            string? s = GetOption(names);
            if (s is null)
            {
                return null;
            }

            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                return v;
            }

            throw new CliUsageException($"Invalid numeric value '{s}' for '--{names[0]}'.");
        }

        public JsonElement? GetJsonElement(params string[] names)
        {
            string? raw = GetOption(names);
            if (raw is null)
            {
                return null;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(raw);
                return doc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                string trimmed = raw.TrimStart();
                if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
                {
                    throw new EditorException(
                        EditorErrorCodes.ValidationFailed,
                        $"Malformed JSON value for '--{names[0]}': {ex.Message}");
                }

                // Treat non-JSON literal as JSON string so shell callers can pass simple strings.
                using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(raw));
                return doc.RootElement.Clone();
            }
        }
    }

    private sealed class CliUsageException(string message) : Exception(message);

    private static readonly HashSet<string> KnownValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "workspace", "bundles", "server-db",
        "text", "base64", "find", "replace",
        "action", "node-id", "target-node-id", "group-index", "x", "y", "orbit", "orbit-index", "limit", "offset",
        "table-name", "filter", "row", "column", "value", "string-value", "mod-id",
        "sql",
        "section", "key", "script", "parent-path",
        "control-id", "control-type", "parent-control-id", "const-name",
        "json-path", "node-index", "target-node-index", "tag", "col", "cell-kind", "tag-index", "line-index",
        "node-type", "label", "property-key", "property-value", "stage", "source-port", "target-port",
        "description", "id", "name", "version", "author", "min-client-version", "output", "other-mod",
        "revision", "mode", "passive-id", "psg", "scope",
    };

    private static readonly HashSet<string> KnownBoolFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "allow-writes", "read-only", "dry-run", "json", "fail-on-warning", "force",
        "resolve-inheritance", "bidirectional", "create-passive-row", "remove", "revert-broken",
        "zip", "no-dat-patch", "allow-delete-workspace-only", "no-stock", "allow-insert",
        "help", "h",
    };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            PrintUsage();
            return CliExitCodes.Ok;
        }

        string command = args[0].ToLowerInvariant();
        string[] rest = args[1..];

        if (command == "mcp")
        {
            return await LocalExile.Editor.Mcp.Program.Main(rest).ConfigureAwait(false);
        }

        if (command == "live")
        {
            return await RunLiveCommandAsync(rest).ConfigureAwait(false);
        }

        if (rest.Any(static a => a is "--help" or "-h"))
        {
            PrintCommandHelp(command);
            return CliExitCodes.Ok;
        }

        ParsedArgs parsed;
        try
        {
            parsed = ParseArguments(rest);
        }
        catch (CliUsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return CliExitCodes.InvalidArgument;
        }

        string workspaceDir = parsed.GetOption("workspace") ?? Directory.GetCurrentDirectory();
        string? bundlesDir = parsed.GetOption("bundles");
        bool allowWrites = parsed.HasFlag("allow-writes") && !parsed.HasFlag("read-only");
        bool dryRun = parsed.HasFlag("dry-run");
        bool failOnWarning = parsed.HasFlag("fail-on-warning");
        string? serverDb = parsed.GetOption("server-db");

        try
        {
            using var workspace = new EditorWorkspace(workspaceDir, bundlesDir, allowWrites);
            using var assets = new AssetService(workspace);

            return command switch
            {
                "inspect" => RunInspect(assets, parsed, failOnWarning),
                "validate" => RunValidate(assets, parsed, failOnWarning),
                "diff" => RunDiff(assets, parsed),
                "patch" => RunPatch(assets, parsed, dryRun, failOnWarning),
                "psg" => RunPsg(assets, parsed, dryRun, failOnWarning),
                "dat" => RunDat(assets, parsed, dryRun, failOnWarning),
                "sqlite" => RunSqlite(assets, parsed, dryRun, failOnWarning),
                "obj" => RunObj(assets, parsed, dryRun, failOnWarning),
                "ui" => RunUi(assets, parsed, dryRun, failOnWarning),
                "terrain" => RunTerrain(assets, parsed, dryRun, failOnWarning),
                "graph" => RunGraph(assets, parsed, dryRun, failOnWarning),
                "mat" => RunMat(assets, parsed, dryRun, failOnWarning),
                "env" => RunEnv(assets, parsed, dryRun, failOnWarning),
                "geal" => RunGeal(assets, parsed, failOnWarning),
                "preflight" => RunPreflight(assets, parsed, serverDb, failOnWarning),
                "snapshot" => RunSnapshot(assets, parsed, serverDb),
                "mod" => RunMod(assets, parsed, serverDb, failOnWarning),
                "revisions" => RunRevisions(assets, parsed),
                "usages" => RunUsages(assets, parsed),
                "server-sync" => RunServerSync(assets, parsed, serverDb),
                _ => UnknownCommand(command),
            };
        }
        catch (CliUsageException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return CliExitCodes.InvalidArgument;
        }
        catch (EditorException ex)
        {
            WriteJson(AssetOperationResult<object>.Failure(ex.ErrorCode, ex.Message, ex.Diagnostics));
            return CliExitCodes.FromErrorCode(ex.ErrorCode);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            WriteJson(AssetOperationResult<object>.Failure(EditorErrorCodes.NotFound, ex.Message));
            return CliExitCodes.NotFound;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            WriteJson(AssetOperationResult<object>.Failure(EditorErrorCodes.InvalidArgument, ex.Message));
            return CliExitCodes.InvalidArgument;
        }
        catch (Exception ex)
        {
            WriteJson(AssetOperationResult<object>.Failure(EditorErrorCodes.InternalError, ex.Message));
            return CliExitCodes.InternalError;
        }
    }

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintUsage();
        return CliExitCodes.InvalidArgument;
    }

    private static ParsedArgs ParseArguments(string[] args)
    {
        var parsed = new ParsedArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                string key = token[2..];
                int eq = key.IndexOf('=');
                if (eq > 0)
                {
                    string optName = key[..eq];
                    string optVal = key[(eq + 1)..];
                    if (!KnownValueOptions.Contains(optName))
                    {
                        throw new CliUsageException($"Unknown argument: {token}");
                    }

                    parsed.Options[optName] = optVal;
                    continue;
                }

                if (KnownBoolFlags.Contains(key))
                {
                    if (key.Equals("read-only", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.Flags.Remove("allow-writes");
                    }
                    else if (key.Equals("allow-writes", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.Flags.Remove("read-only");
                    }

                    parsed.Flags.Add(key);
                    continue;
                }

                if (KnownValueOptions.Contains(key))
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new CliUsageException($"Missing value for option '--{key}'.");
                    }

                    parsed.Options[key] = args[++i];
                    continue;
                }

                throw new CliUsageException($"Unknown argument: {token}");
            }

            if (token == "-h")
            {
                parsed.Flags.Add("help");
                continue;
            }

            parsed.Positionals.Add(token);
        }

        return parsed;
    }

    // -------------------------------------------------------------------------
    // Generic commands
    // -------------------------------------------------------------------------

    private static int RunInspect(AssetService assets, ParsedArgs parsed, bool failOnWarning)
    {
        string path = RequirePositional(parsed, 0, "inspect", "<asset-path>");
        AssetReadResult res = assets.ReadAsset(path);
        WriteJson(AssetOperationResult<AssetReadResult>.Success(res));
        return failOnWarning && HasWarnings(res.Parsed) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
    }

    private static int RunValidate(AssetService assets, ParsedArgs parsed, bool failOnWarning)
    {
        string path = RequirePositional(parsed, 0, "validate", "<asset-path>");
        AssetValidateResult res = assets.ValidateAsset(path);
        bool failedByWarning = res.Valid && failOnWarning && HasWarningDiagnostics(res.Diagnostics);
        if (!res.Valid || failedByWarning)
        {
            string message = !res.Valid
                ? $"Validation failed for '{res.VirtualPath}' with {res.Diagnostics.Count(static d => string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase))} error(s)."
                : $"Validation failed for '{res.VirtualPath}' due to warning(s) (--fail-on-warning).";
            WriteJson(new
            {
                ok = false,
                errorCode = EditorErrorCodes.ValidationFailed,
                errorMessage = message,
                data = res,
                diagnostics = res.Diagnostics,
            });
            return CliExitCodes.ValidationFailed;
        }

        WriteJson(AssetOperationResult<AssetValidateResult>.Success(res, diagnostics: res.Diagnostics));
        return CliExitCodes.Ok;
    }

    private static int RunDiff(AssetService assets, ParsedArgs parsed)
    {
        string path = RequirePositional(parsed, 0, "diff", "<asset-path>");
        SemanticDiff diff = assets.DiffAsset(path, parsed.GetOption("text"));
        WriteJson(AssetOperationResult<SemanticDiff>.Success(diff));
        return CliExitCodes.Ok;
    }

    private static int RunPatch(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string path = RequirePositional(parsed, 0, "patch", "<asset-path>");
        var req = new AssetPatchRequest(
            Text: parsed.GetOption("text"),
            Base64: parsed.GetOption("base64"),
            Find: parsed.GetOption("find"),
            Replace: parsed.GetOption("replace"));
        AssetOperationResult<AssetReadResult> res = assets.PatchAsset(path, req, dryRun);
        return EmitOperationResult(res, failOnWarning);
    }

    // -------------------------------------------------------------------------
    // Domain subcommands
    // -------------------------------------------------------------------------

    private static int RunPsg(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "psg", "inspect|validate|edit");
        string path = RequirePositional(parsed, 1, $"psg {sub}", "<path>");
        switch (sub)
        {
            case "inspect":
            {
                PsgInspectResult res = assets.Psg.Inspect(
                    path,
                    parsed.GetUInt("node-id"),
                    parsed.GetInt("group-index"),
                    parsed.GetInt("limit") ?? 100);
                WriteJson(AssetOperationResult<PsgInspectResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "validate":
            {
                PsgValidateResult res = assets.Psg.Validate(path);
                WriteJson(AssetOperationResult<PsgValidateResult>.Success(res));
                if (!res.Valid)
                {
                    return CliExitCodes.ValidationFailed;
                }

                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "edit":
            {
                string action = parsed.RequireOption("action");
                if (string.Equals(action, "add_node", StringComparison.OrdinalIgnoreCase)
                    && parsed.HasFlag("create-passive-row"))
                {
                    var graphReq = new GraphEditRequest(
                        Action: "add_node",
                        NodeId: parsed.GetUInt("node-id")?.ToString(CultureInfo.InvariantCulture),
                        X: parsed.GetFloat("x"),
                        Y: parsed.GetFloat("y"),
                        GroupIndex: parsed.GetInt("group-index"),
                        Orbit: parsed.GetUInt("orbit"),
                        OrbitIndex: parsed.GetUInt("orbit-index"));
                    return EmitOperationResult(assets.Graph.Edit(path, graphReq, dryRun), failOnWarning);
                }

                var req = new PsgEditRequest(
                    Action: action,
                    NodeId: parsed.GetUInt("node-id"),
                    TargetNodeId: parsed.GetUInt("target-node-id"),
                    GroupIndex: parsed.GetInt("group-index"),
                    X: parsed.GetFloat("x"),
                    Y: parsed.GetFloat("y"),
                    Orbit: parsed.GetUInt("orbit"),
                    OrbitIndex: parsed.GetUInt("orbit-index"),
                    Bidirectional: parsed.HasFlag("bidirectional"));
                return EmitOperationResult(assets.Psg.Edit(path, req, dryRun), failOnWarning);
            }
            default:
                throw new CliUsageException($"Unknown psg subcommand '{sub}'. Expected: inspect, validate, edit.");
        }
    }

    private static int RunDat(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "dat", "inspect|edit|patch-export");
        switch (sub)
        {
            case "inspect":
            {
                string path = RequirePositional(parsed, 1, "dat inspect", "<path>");
                DatInspectResult res = assets.Data.InspectDat(
                    path,
                    parsed.GetOption("table-name"),
                    parsed.GetInt("offset") ?? 0,
                    parsed.GetInt("limit") ?? 50,
                    parsed.GetOption("filter"));
                WriteJson(AssetOperationResult<DatInspectResult>.Success(res));
                return CliExitCodes.Ok;
            }
            case "edit":
            {
                string path = RequirePositional(parsed, 1, "dat edit", "<path>");
                int rowIndex = parsed.RequireInt("row");
                string col = parsed.RequireOption("column");
                string? val = parsed.GetOption("value");
                string? tableName = parsed.GetOption("table-name");
                bool force = parsed.HasFlag("force");
                return EmitOperationResult(assets.Data.EditDatCell(path, rowIndex, col, val, tableName, dryRun, force: force), failOnWarning);
            }
            case "patch-export":
            {
                string? path = parsed.Positionals.Count > 1 ? parsed.Positionals[1] : null;
                string modId = parsed.GetOption("mod-id") ?? "workspace-mod";
                if (!string.IsNullOrWhiteSpace(path))
                {
                    DatPatchTableExportResult res = assets.DatPatchExport.ExportTablePatch(path, modId);
                    WriteJson(AssetOperationResult<DatPatchTableExportResult>.Success(res));
                    return failOnWarning && !string.IsNullOrWhiteSpace(res.Warning) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
                }

                DatPatchBundleExportResult bundle = assets.DatPatchExport.ExportAllModifiedTables(modId);
                WriteJson(AssetOperationResult<DatPatchBundleExportResult>.Success(bundle));
                return CliExitCodes.Ok;
            }
            default:
                throw new CliUsageException($"Unknown dat subcommand '{sub}'. Expected: inspect, edit, patch-export.");
        }
    }

    private static int RunSqlite(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "sqlite", "schema|query|stage");
        string path = RequirePositional(parsed, 1, $"sqlite {sub}", "<path>");
        switch (sub)
        {
            case "schema":
                WriteJson(AssetOperationResult<SqliteSchemaResult>.Success(assets.Data.GetSqliteSchema(path)));
                return CliExitCodes.Ok;
            case "query":
            {
                string sql = parsed.RequireOption("sql");
                WriteJson(AssetOperationResult<SqliteQueryResult>.Success(
                    assets.Data.QuerySqlite(path, sql, parsed.GetInt("limit") ?? 200)));
                return CliExitCodes.Ok;
            }
            case "stage":
            {
                string sql = parsed.RequireOption("sql");
                bool effectiveDryRun = dryRun || !assets.Workspace.AllowWrites;
                return EmitOperationResult(assets.Data.StageSqlite(path, sql, effectiveDryRun), failOnWarning);
            }
            default:
                throw new CliUsageException($"Unknown sqlite subcommand '{sub}'. Expected: schema, query, stage.");
        }
    }

    private static int RunObj(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "obj", "inspect|resolve|edit");
        string path = RequirePositional(parsed, 1, $"obj {sub}", "<path>");
        switch (sub)
        {
            case "inspect":
            {
                ObjInspectResult res = assets.Obj.Inspect(path, parsed.HasFlag("resolve-inheritance"));
                WriteJson(AssetOperationResult<ObjInspectResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "resolve":
            {
                ObjInheritanceChainResult res = assets.Obj.ResolveInheritanceChain(path);
                WriteJson(AssetOperationResult<ObjInheritanceChainResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "edit":
            {
                var req = new ObjEditRequest(
                    Action: parsed.RequireOption("action"),
                    Section: parsed.GetOption("section"),
                    Key: parsed.GetOption("key"),
                    Value: parsed.GetOption("value"),
                    ScriptSource: parsed.GetOption("script"),
                    ParentPath: parsed.GetOption("parent-path"));
                return EmitOperationResult(assets.Obj.Edit(path, req, dryRun), failOnWarning);
            }
            default:
                throw new CliUsageException($"Unknown obj subcommand '{sub}'. Expected: inspect, resolve, edit.");
        }
    }

    private static int RunUi(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "ui", "inspect|edit");
        string path = RequirePositional(parsed, 1, $"ui {sub}", "<path>");
        switch (sub)
        {
            case "inspect":
            {
                UiInspectResult res = assets.Ui.Inspect(path);
                WriteJson(AssetOperationResult<UiInspectResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "edit":
            {
                var req = new UiEditRequest(
                    Action: parsed.RequireOption("action"),
                    ControlId: parsed.GetOption("control-id"),
                    ControlType: parsed.GetOption("control-type"),
                    ParentControlId: parsed.GetOption("parent-control-id"),
                    Key: parsed.GetOption("key"),
                    Value: parsed.GetOption("value"),
                    ConstName: parsed.GetOption("const-name"),
                    Force: parsed.HasFlag("force"));
                return EmitOperationResult(assets.Ui.Edit(path, req, dryRun), failOnWarning);
            }
            default:
                throw new CliUsageException($"Unknown ui subcommand '{sub}'. Expected: inspect, edit.");
        }
    }

    private static int RunTerrain(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "terrain", "inspect|edit");
        string path = RequirePositional(parsed, 1, $"terrain {sub}", "<path>");
        switch (sub)
        {
            case "inspect":
            {
                TerrainInspectResult res = assets.Terrain.Inspect(path);
                WriteJson(AssetOperationResult<TerrainInspectResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "edit":
            {
                var req = new TerrainEditRequest(
                    Action: parsed.RequireOption("action"),
                    Key: parsed.GetOption("key"),
                    JsonPath: parsed.GetOption("json-path"),
                    Value: parsed.GetJsonElement("value"),
                    StringValue: parsed.GetOption("string-value"),
                    NodeIndex: parsed.GetInt("node-index"),
                    TargetNodeIndex: parsed.GetInt("target-node-index"),
                    X: parsed.GetInt("x"),
                    Y: parsed.GetInt("y"),
                    Tag: parsed.GetOption("tag"),
                    Row: parsed.GetInt("row"),
                    Col: parsed.GetInt("col"),
                    CellKind: parsed.GetOption("cell-kind"),
                    TagIndex: parsed.GetInt("tag-index"),
                    LineIndex: parsed.GetInt("line-index"));
                return EmitOperationResult(assets.Terrain.Edit(path, req, dryRun), failOnWarning);
            }
            default:
                throw new CliUsageException($"Unknown terrain subcommand '{sub}'. Expected: inspect, edit.");
        }
    }

    private static int RunGraph(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "graph", "inspect|edit");
        string path = RequirePositional(parsed, 1, $"graph {sub}", "<path>");
        switch (sub)
        {
            case "inspect":
            {
                GraphDocumentResult res = assets.Graph.Inspect(path);
                WriteJson(AssetOperationResult<GraphDocumentResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "edit":
            {
                var req = new GraphEditRequest(
                    Action: parsed.RequireOption("action"),
                    NodeId: parsed.GetOption("node-id"),
                    TargetNodeId: parsed.GetOption("target-node-id"),
                    NodeType: parsed.GetOption("node-type"),
                    Label: parsed.GetOption("label"),
                    X: parsed.GetDouble("x"),
                    Y: parsed.GetDouble("y"),
                    PropertyKey: parsed.GetOption("property-key"),
                    PropertyValue: parsed.GetOption("property-value"),
                    GroupIndex: parsed.GetInt("group-index"),
                    Orbit: parsed.GetUInt("orbit"),
                    OrbitIndex: parsed.GetUInt("orbit-index"),
                    Stage: parsed.GetOption("stage"),
                    SourcePort: parsed.GetOption("source-port"),
                    TargetPort: parsed.GetOption("target-port"),
                    Bidirectional: parsed.HasFlag("bidirectional") ? true : null);
                return EmitOperationResult(assets.Graph.Edit(path, req, dryRun), failOnWarning);
            }
            default:
                throw new CliUsageException($"Unknown graph subcommand '{sub}'. Expected: inspect, edit.");
        }
    }

    private static int RunMat(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "mat", "inspect|edit");
        string path = RequirePositional(parsed, 1, $"mat {sub}", "<path>");
        switch (sub)
        {
            case "inspect":
            {
                MaterialInspectResult res = assets.ShaderEnv.InspectMaterial(path);
                WriteJson(AssetOperationResult<MaterialInspectResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "edit":
            {
                return EmitOperationResult(
                    assets.ShaderEnv.EditMaterial(
                        path,
                        parsed.RequireOption("action"),
                        jsonPath: parsed.GetOption("json-path"),
                        value: parsed.GetJsonElement("value"),
                        stringValue: parsed.GetOption("string-value"),
                        dryRun: dryRun),
                    failOnWarning);
            }
            default:
                throw new CliUsageException($"Unknown mat subcommand '{sub}'. Expected: inspect, edit.");
        }
    }

    private static int RunEnv(AssetService assets, ParsedArgs parsed, bool dryRun, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "env", "inspect|patch");
        string path = RequirePositional(parsed, 1, $"env {sub}", "<path>");
        switch (sub)
        {
            case "inspect":
            {
                EnvInspectResult res = assets.ShaderEnv.InspectEnv(path);
                WriteJson(AssetOperationResult<EnvInspectResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "patch":
            {
                return EmitOperationResult(
                    assets.ShaderEnv.PatchEnv(
                        path,
                        parsed.RequireOption("json-path"),
                        value: parsed.GetJsonElement("value"),
                        stringValue: parsed.GetOption("string-value"),
                        remove: parsed.HasFlag("remove"),
                        dryRun: dryRun),
                    failOnWarning);
            }
            default:
                throw new CliUsageException($"Unknown env subcommand '{sub}'. Expected: inspect, patch.");
        }
    }

    private static int RunGeal(AssetService assets, ParsedArgs parsed, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "geal", "inspect|validate");
        string? path = parsed.Positionals.Count > 1 ? parsed.Positionals[1] : null;
        string? script = parsed.GetOption("script");
        switch (sub)
        {
            case "inspect":
            {
                GealInspectResult res = assets.Obj.InspectGeal(path, script);
                WriteJson(AssetOperationResult<GealInspectResult>.Success(res));
                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "validate":
            {
                GealValidateResult res = assets.Obj.ValidateGeal(path, script);
                WriteJson(AssetOperationResult<GealValidateResult>.Success(res));
                if (!res.Valid)
                {
                    return CliExitCodes.ValidationFailed;
                }

                return failOnWarning && HasWarningDiagnostics(res.Diagnostics) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            default:
                throw new CliUsageException($"Unknown geal subcommand '{sub}'. Expected: inspect, validate.");
        }
    }

    private static int RunPreflight(AssetService assets, ParsedArgs parsed, string? serverDb, bool failOnWarning)
    {
        bool revertBroken = parsed.HasFlag("revert-broken");
        PreflightReport report = assets.Preflight.ValidateWorkspace(serverDb);
        if (revertBroken)
        {
            assets.Workspace.EnsureWritesAllowed();
            IReadOnlyList<string> reverted = assets.Preflight.RevertBrokenOverrides(report.BrokenVirtualPaths, assets.Revisions);
            PreflightReport after = assets.Preflight.ValidateWorkspace(serverDb);
            object payload = new { before = report, revertedPaths = reverted, after };
            if (!after.Ok)
            {
                WriteJson(new AssetOperationResult<object>(
                    Ok: false,
                    Data: payload,
                    ErrorCode: EditorErrorCodes.ValidationFailed,
                    ErrorMessage: $"Preflight failed with {after.Issues.Count(static i => i.Severity == "error")} error(s)."));
                return CliExitCodes.ValidationFailed;
            }

            WriteJson(AssetOperationResult<object>.Success(payload));
            return failOnWarning && HasPreflightWarnings(after) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
        }

        if (!report.Ok)
        {
            WriteJson(new AssetOperationResult<PreflightReport>(
                Ok: false,
                Data: report,
                ErrorCode: EditorErrorCodes.ValidationFailed,
                ErrorMessage: $"Preflight failed with {report.Issues.Count(static i => i.Severity == "error")} error(s)."));
            return CliExitCodes.ValidationFailed;
        }

        WriteJson(AssetOperationResult<PreflightReport>.Success(report));
        return failOnWarning && HasPreflightWarnings(report) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
    }

    private static int RunSnapshot(AssetService assets, ParsedArgs parsed, string? serverDb)
    {
        string sub = RequireSubcommand(parsed, "snapshot", "list|create|restore|delete|changes|reset-all");
        switch (sub)
        {
            case "list":
                WriteJson(AssetOperationResult<IReadOnlyList<WorkspaceSnapshotInfo>>.Success(assets.Snapshots.ListSnapshots()));
                return CliExitCodes.Ok;
            case "create":
            {
                string name = RequirePositional(parsed, 1, "snapshot create", "<name>");
                WorkspaceSnapshotInfo info = assets.Snapshots.CreateSnapshot(name, parsed.GetOption("description"));
                WriteJson(AssetOperationResult<WorkspaceSnapshotInfo>.Success(info));
                return CliExitCodes.Ok;
            }
            case "restore":
            {
                string target = RequirePositional(parsed, 1, "snapshot restore", "<id-or-name>");
                SnapshotRestoreResult res = assets.Snapshots.RestoreSnapshot(target);
                WriteJson(AssetOperationResult<SnapshotRestoreResult>.Success(res));
                return CliExitCodes.Ok;
            }
            case "delete":
            {
                string target = RequirePositional(parsed, 1, "snapshot delete", "<id-or-name>");
                bool deleted = assets.Snapshots.DeleteSnapshot(target);
                if (!deleted)
                {
                    WriteJson(AssetOperationResult<object>.Failure(EditorErrorCodes.NotFound, $"Snapshot '{target}' not found."));
                    return CliExitCodes.NotFound;
                }

                WriteJson(AssetOperationResult<object>.Success(new { deleted = true, snapshotIdOrName = target }));
                return CliExitCodes.Ok;
            }
            case "changes":
                WriteJson(AssetOperationResult<WorkspaceChangesReport>.Success(assets.Snapshots.BuildChangesSummary()));
                return CliExitCodes.Ok;
            case "reset-all":
            {
                ServerPassiveSyncService? sync = !string.IsNullOrWhiteSpace(serverDb)
                    ? new ServerPassiveSyncService(serverDb, assets.Workspace.WorkspaceRoot)
                    : null;
                ResetAllToStockResult res = assets.Snapshots.ResetAllToStock(sync);
                WriteJson(AssetOperationResult<ResetAllToStockResult>.Success(res));
                return CliExitCodes.Ok;
            }
            default:
                throw new CliUsageException($"Unknown snapshot subcommand '{sub}'. Expected: list, create, restore, delete, changes, reset-all.");
        }
    }

    private static int RunMod(AssetService assets, ParsedArgs parsed, string? serverDb, bool failOnWarning)
    {
        string sub = RequireSubcommand(parsed, "mod", "package|conflicts|dat-patch");
        switch (sub)
        {
            case "package":
            {
                assets.Workspace.EnsureWritesAllowed();
                var req = new ModPackageRequest(
                    Id: parsed.RequireOption("id"),
                    Name: parsed.GetOption("name") ?? string.Empty,
                    Version: parsed.GetOption("version") ?? "1.0.0",
                    Author: parsed.GetOption("author") ?? "Modder",
                    Description: parsed.GetOption("description") ?? string.Empty,
                    MinClientVersion: parsed.GetOption("min-client-version") ?? "0.5.0",
                    OutputDirectory: parsed.RequireOption("output"),
                    CreateZip: parsed.HasFlag("zip"),
                    ConvertDatToPatchJson: !parsed.HasFlag("no-dat-patch"),
                    ServerDbPath: serverDb);
                ModPackageResult res = assets.ModPackager.PackageMod(req);
                if (!res.Ok)
                {
                    string code = res.BlockedByPreflight ? EditorErrorCodes.ValidationFailed : EditorErrorCodes.InvalidArgument;
                    WriteJson(new AssetOperationResult<ModPackageResult>(
                        Ok: false,
                        Data: res,
                        ErrorCode: code,
                        ErrorMessage: res.Summary));
                    return CliExitCodes.FromErrorCode(code);
                }

                WriteJson(AssetOperationResult<ModPackageResult>.Success(res));
                return CliExitCodes.Ok;
            }
            case "conflicts":
            {
                ModConflictReport report = assets.ModConflicts.Analyze(parsed.GetOption("other-mod"));
                WriteJson(AssetOperationResult<ModConflictReport>.Success(report));
                if (report.ConflictCount > 0)
                {
                    return CliExitCodes.Conflict;
                }

                return failOnWarning && report.DriftCount > 0 ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
            }
            case "dat-patch":
            {
                string? path = parsed.Positionals.Count > 1 ? parsed.Positionals[1] : null;
                string modId = parsed.GetOption("mod-id") ?? "workspace-mod";
                if (!string.IsNullOrWhiteSpace(path))
                {
                    DatPatchTableExportResult res = assets.DatPatchExport.ExportTablePatch(path, modId);
                    WriteJson(AssetOperationResult<DatPatchTableExportResult>.Success(res));
                    return failOnWarning && !string.IsNullOrWhiteSpace(res.Warning) ? CliExitCodes.ValidationFailed : CliExitCodes.Ok;
                }

                DatPatchBundleExportResult bundle = assets.DatPatchExport.ExportAllModifiedTables(modId);
                WriteJson(AssetOperationResult<DatPatchBundleExportResult>.Success(bundle));
                return CliExitCodes.Ok;
            }
            default:
                throw new CliUsageException($"Unknown mod subcommand '{sub}'. Expected: package, conflicts, dat-patch.");
        }
    }

    private static int RunRevisions(AssetService assets, ParsedArgs parsed)
    {
        string sub = RequireSubcommand(parsed, "revisions", "list|restore|reset");
        string path = RequirePositional(parsed, 1, $"revisions {sub}", "<path>");
        switch (sub)
        {
            case "list":
                WriteJson(AssetOperationResult<IReadOnlyList<RevisionEntry>>.Success(assets.Revisions.ListRevisions(path)));
                return CliExitCodes.Ok;
            case "restore":
            {
                string revId = parsed.RequireOption("revision");
                RestoreRevisionResult res = assets.Revisions.RestoreRevision(path, revId);
                WriteJson(AssetOperationResult<object>.Success(new
                {
                    virtualPath = res.VirtualPath,
                    restoredRevisionId = res.RestoredRevisionId,
                    preRestoreRevisionId = res.PreRestoreRevisionId,
                    byteLength = res.RestoredBytes.Length,
                    message = res.Message,
                }, mutated: [res.VirtualPath]));
                return CliExitCodes.Ok;
            }
            case "reset":
            {
                ResetToStockResult res = assets.Revisions.ResetToStockDefault(
                    path,
                    parsed.HasFlag("allow-delete-workspace-only"));
                WriteJson(AssetOperationResult<object>.Success(new
                {
                    virtualPath = res.VirtualPath,
                    resetPerformed = res.ResetPerformed,
                    hadWorkspaceOverride = res.HadWorkspaceOverride,
                    stockExists = res.StockExists,
                    preResetRevisionId = res.PreResetRevisionId,
                    stockByteLength = res.StockBytes?.Length,
                    message = res.Message,
                }, mutated: res.ResetPerformed ? [res.VirtualPath] : []));
                return CliExitCodes.Ok;
            }
            default:
                throw new CliUsageException($"Unknown revisions subcommand '{sub}'. Expected: list, restore, reset.");
        }
    }

    private static int RunUsages(AssetService assets, ParsedArgs parsed)
    {
        string query = RequirePositional(parsed, 0, "usages", "<query>");
        AssetUsageReport report = assets.ReferenceIndex.FindUsages(
            query,
            includeStock: !parsed.HasFlag("no-stock"),
            maxResults: parsed.GetInt("limit") ?? 200);
        WriteJson(AssetOperationResult<AssetUsageReport>.Success(report));
        return CliExitCodes.Ok;
    }

    private static int RunServerSync(AssetService assets, ParsedArgs parsed, string? serverDb)
    {
        assets.Workspace.EnsureWritesAllowed();
        string sub = RequireSubcommand(parsed, "server-sync", "sync|restore");
        if (string.IsNullOrWhiteSpace(serverDb))
        {
            throw new CliUsageException("Missing required option '--server-db <path>'.");
        }

        var sync = new ServerPassiveSyncService(serverDb, assets.Workspace.WorkspaceRoot);
        switch (sub)
        {
            case "sync":
            {
                string? mode = parsed.GetOption("mode")?.Trim().ToLowerInvariant();
                uint? passiveId = parsed.GetUInt("passive-id");
                string? psgPath = parsed.GetOption("psg");
                bool allowInsert = parsed.HasFlag("allow-insert");

                if (string.IsNullOrWhiteSpace(mode))
                {
                    if (passiveId.HasValue && !string.IsNullOrWhiteSpace(psgPath))
                    {
                        mode = "both";
                    }
                    else if (passiveId.HasValue)
                    {
                        mode = "passive";
                    }
                    else if (!string.IsNullOrWhiteSpace(psgPath))
                    {
                        mode = "graph";
                    }
                    else
                    {
                        throw new CliUsageException("server-sync sync requires '--passive-id <u32>' and/or '--psg <path>'.");
                    }
                }

                ServerPassiveSyncResult? passiveRes = null;
                ServerPassiveGraphSyncResult? graphRes = null;

                if (mode is "passive" or "both")
                {
                    if (!passiveId.HasValue)
                    {
                        throw new CliUsageException("Missing required option '--passive-id <u32>'.");
                    }

                    PassiveSkillEffectInfo? effect = assets.Data.GetPassiveSkillEffect(passiveId.Value);
                    if (effect is null)
                    {
                        WriteJson(AssetOperationResult<object>.Failure(
                            EditorErrorCodes.NotFound,
                            $"PassiveSkillGraphId {passiveId.Value} not found in Data/PassiveSkills.datc64."));
                        return CliExitCodes.NotFound;
                    }

                    passiveRes = sync.SyncPassiveSkillEffect(effect, allowInsert);
                }

                if (mode is "graph" or "both")
                {
                    if (string.IsNullOrWhiteSpace(psgPath))
                    {
                        throw new CliUsageException("Missing required option '--psg <path>'.");
                    }

                    string canonical = assets.Workspace.NormalizeVirtualPath(psgPath);
                    byte[] bytes = assets.Workspace.ReadBytes(canonical, out _);
                    PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);
                    graphRes = sync.SyncGraphToServerDb(canonical, doc, bytes, id => assets.Data.GetPassiveSkillEffect(id));
                }

                if (mode is not ("passive" or "graph" or "both"))
                {
                    throw new CliUsageException($"Invalid mode '{mode}'. Expected: passive, graph, or both.");
                }

                bool ok = (passiveRes is null || passiveRes.Synced) && (graphRes is null || graphRes.Synced);
                if (!ok)
                {
                    string err = passiveRes is { Synced: false } ? passiveRes.Message
                        : graphRes is { Synced: false } ? graphRes.Message
                        : "Server passive sync failed.";
                    WriteJson(new AssetOperationResult<object>(
                        Ok: false,
                        Data: new { mode, serverDb, passiveResult = passiveRes, graphResult = graphRes },
                        ErrorCode: EditorErrorCodes.ValidationFailed,
                        ErrorMessage: err));
                    return CliExitCodes.ValidationFailed;
                }

                WriteJson(AssetOperationResult<object>.Success(new { mode, serverDb, passiveResult = passiveRes, graphResult = graphRes }));
                return CliExitCodes.Ok;
            }
            case "restore":
            {
                string scope = (parsed.GetOption("scope") ?? "all").Trim().ToLowerInvariant();
                string? psgPath = parsed.GetOption("psg");
                ServerPassiveResetResult? rowsRes = null;
                ServerPassiveResetResult? graphsRes = null;
                switch (scope)
                {
                    case "rows":
                        rowsRes = sync.RestoreStockRows();
                        break;
                    case "graphs":
                        graphsRes = sync.RestoreStockGraphs();
                        break;
                    case "graph":
                        if (string.IsNullOrWhiteSpace(psgPath))
                        {
                            throw new CliUsageException("Missing required option '--psg <path>' for scope 'graph'.");
                        }

                        graphsRes = sync.RestoreStockGraph(psgPath);
                        break;
                    case "all":
                        rowsRes = sync.RestoreStockRows();
                        graphsRes = sync.RestoreStockGraphs();
                        break;
                    default:
                        throw new CliUsageException($"Invalid scope '{scope}'. Expected: all, rows, graphs, or graph.");
                }

                WriteJson(AssetOperationResult<object>.Success(new { scope, serverDb, rowsResult = rowsRes, graphsResult = graphsRes }));
                return CliExitCodes.Ok;
            }
            default:
                throw new CliUsageException($"Unknown server-sync subcommand '{sub}'. Expected: sync, restore.");
        }
    }

    private static async Task<int> RunLiveCommandAsync(string[] rest)
    {
        if (rest.Length == 0 || rest[0] is "--help" or "-h" or "help")
        {
            Console.Error.WriteLine("Usage: le-editor live mcp [--client-url <url>] [--client-token-file <path>] [--server-url <url>] [--server-token-file <path>] [--search-dir <dir>] [--read-only | --allow-writes]");
            return CliExitCodes.Ok;
        }

        string sub = rest[0].ToLowerInvariant();
        if (sub == "mcp")
        {
            return await LocalExile.Editor.LiveMcp.Program.Main(rest[1..]).ConfigureAwait(false);
        }

        Console.Error.WriteLine($"Unknown live subcommand '{sub}'. Expected: mcp.");
        return CliExitCodes.InvalidArgument;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string RequireSubcommand(ParsedArgs parsed, string command, string expected)
    {
        if (parsed.Positionals.Count == 0 || string.IsNullOrWhiteSpace(parsed.Positionals[0]))
        {
            throw new CliUsageException($"Missing subcommand for '{command}'. Expected: {expected}.");
        }

        return parsed.Positionals[0].ToLowerInvariant();
    }

    private static string RequirePositional(ParsedArgs parsed, int index, string command, string placeholder)
    {
        if (parsed.Positionals.Count <= index || string.IsNullOrWhiteSpace(parsed.Positionals[index]))
        {
            throw new CliUsageException($"Missing {placeholder} for '{command}'.");
        }

        return parsed.Positionals[index];
    }

    private static int EmitOperationResult<T>(AssetOperationResult<T> result, bool failOnWarning)
    {
        WriteJson(result);
        if (!result.Ok)
        {
            return CliExitCodes.FromErrorCode(result.ErrorCode);
        }

        if (failOnWarning && HasWarningDiagnostics(result.Diagnostics))
        {
            return CliExitCodes.ValidationFailed;
        }

        return CliExitCodes.Ok;
    }

    private static bool HasWarningDiagnostics(IReadOnlyList<EditorDiagnostic>? diagnostics)
        => diagnostics is not null
            && diagnostics.Any(static d => string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase));

    private static bool HasPreflightWarnings(PreflightReport report)
        => report.Issues.Any(static i => string.Equals(i.Severity, "warning", StringComparison.OrdinalIgnoreCase));

    private static bool HasWarnings(object? parsed) => parsed switch
    {
        PsgInspectResult p => HasWarningDiagnostics(p.Diagnostics),
        ObjInspectResult o => HasWarningDiagnostics(o.Diagnostics),
        UiInspectResult u => HasWarningDiagnostics(u.Diagnostics),
        TerrainInspectResult t => HasWarningDiagnostics(t.Diagnostics),
        MaterialInspectResult m => HasWarningDiagnostics(m.Diagnostics),
        EnvInspectResult e => HasWarningDiagnostics(e.Diagnostics),
        FxGraphInspectResult f => HasWarningDiagnostics(f.Diagnostics),
        GraphDocumentResult g => HasWarningDiagnostics(g.Diagnostics),
        _ => false,
    };

    private static void WriteJson<T>(T value)
        => Console.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    private static void PrintCommandHelp(string command)
    {
        Console.Error.WriteLine($"Usage: le-editor {command} <subcommand|args> --workspace <dir> [--bundles <dir>] [--json] [--dry-run] [--allow-writes | --read-only] [--fail-on-warning] [--server-db <path>]");
    }

    private static void PrintUsage()
    {
        Console.Error.WriteLine(
            "Usage: le-editor <command> [subcommand] [args] --workspace <dir> [--bundles <dir>] [--json] [--dry-run] [--allow-writes | --read-only] [--fail-on-warning] [--server-db <path>]");
        Console.Error.WriteLine(
            "Commands: inspect, validate, diff, patch, mcp, psg, dat, sqlite, obj, ui, terrain, graph, mat, env, geal, preflight, snapshot, mod, revisions, usages, server-sync, live");
        Console.Error.WriteLine(
            "Exit codes: 0=OK, 1=ERR_INTERNAL, 2=ERR_INVALID_ARGUMENT, 3=ERR_NOT_FOUND, 4=ERR_VALIDATION_FAILED/WARNING, 5=ERR_READ_ONLY_MODE, 6=ERR_PATH_OUTSIDE_WORKSPACE, 7=ERR_SQL_UNSAFE, 8=ERR_UNSUPPORTED_FORMAT, 9=ERR_CONFLICT");
    }
}
