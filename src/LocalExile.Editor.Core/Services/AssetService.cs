using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.Objects;
using LocalExile.Client.AssetPipeline.Terrain;
using LocalExile.Client.AssetPipeline.UI;
using LocalExile.Client.AssetPipeline.Vfx;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Diff;
using LocalExile.Editor.Core.Tools;
using LocalExile.Editor.Core.Transactions;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record AssetReadResult(
    string VirtualPath,
    string Source,
    string Format,
    int SizeBytes,
    bool IsBinary,
    string? Text = null,
    string? Base64 = null,
    object? Parsed = null);

public sealed record AssetValidateResult(
    string VirtualPath,
    string Format,
    bool Valid,
    IReadOnlyList<EditorDiagnostic> Diagnostics);

public sealed record AssetPatchRequest(
    string? Text = null,
    string? Base64 = null,
    string? Find = null,
    string? Replace = null);

public sealed record UndoRedoResult(
    string TransactionId,
    string Description,
    IReadOnlyList<string> RestoredPaths,
    int RemainingUndoCount,
    int RemainingRedoCount);

/// <summary>Unified headless facade driving all LocalExile editor families (F1, F2, F3, F4, F5, F7, F9).</summary>
public interface IAssetService : IDisposable
{
    EditorWorkspace Workspace { get; }
    DocumentSession Session { get; }
    WorkspaceTransactionLog TransactionLog { get; }
    PsgService Psg { get; }
    ObjFileService Obj { get; }
    UiService Ui { get; }
    TerrainService Terrain { get; }
    DataTableService Data { get; }
    ShaderEnvService ShaderEnv { get; }
    GraphService Graph { get; }
    ExternalToolRegistry ExternalTools { get; }

    AssetReadResult ReadAsset(string virtualPath);
    AssetValidateResult ValidateAsset(string virtualPath);
    SemanticDiff DiffAsset(string virtualPath, string? proposedText = null);
    AssetOperationResult<AssetReadResult> PatchAsset(string virtualPath, AssetPatchRequest request, bool dryRun = false);
    AssetOperationResult<UndoRedoResult> Undo();
    AssetOperationResult<UndoRedoResult> Redo();
}

public sealed class AssetService : IAssetService
{
    public EditorWorkspace Workspace => Session.Workspace;
    public DocumentSession Session { get; }
    public WorkspaceTransactionLog TransactionLog => Session.WorkspaceLog;
    public PsgService Psg { get; }
    public ObjFileService Obj { get; }
    public UiService Ui { get; }
    public TerrainService Terrain { get; }
    public DataTableService Data { get; }
    public ShaderEnvService ShaderEnv { get; }
    public GraphService Graph { get; }
    public ExternalToolRegistry ExternalTools { get; }

    public AssetService(EditorWorkspace workspace, ExternalToolRegistry? externalTools = null)
        : this(new DocumentSession(workspace), externalTools)
    {
    }

    public AssetService(DocumentSession session, ExternalToolRegistry? externalTools = null)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Psg = new PsgService(session);
        Obj = new ObjFileService(session);
        Ui = new UiService(session);
        Terrain = new TerrainService(session);
        Data = new DataTableService(session);
        ShaderEnv = new ShaderEnvService(session);
        Graph = new GraphService(session, Psg, Terrain, ShaderEnv);
        ExternalTools = externalTools ?? new ExternalToolRegistry();
    }

    public AssetReadResult ReadAsset(string virtualPath)
    {
        string canonical = Workspace.NormalizeVirtualPath(virtualPath);
        string ext = Path.GetExtension(canonical).ToLowerInvariant();

        if (ext is ".db" or ".sqlite" or ".sqlite3")
        {
            string full = Workspace.ResolveWorkspaceFullPath(canonical);
            int sizeBytes = File.Exists(full) ? (int)Math.Min(new FileInfo(full).Length, int.MaxValue) : -1;
            SqliteSchemaResult schema = Data.GetSqliteSchema(canonical);
            return new AssetReadResult(canonical, "workspace", "sqlite", sizeBytes, IsBinary: true, Parsed: schema);
        }

        byte[] bytes = Workspace.ReadBytes(canonical, out string source);

        if (ext == ".psg")
        {
            PsgInspectResult psg = Psg.Inspect(canonical);
            return new AssetReadResult(canonical, source, "psg", bytes.Length, IsBinary: true, Base64: Convert.ToBase64String(bytes), Parsed: psg);
        }

        if (ext is ".datc64" or ".datcl64")
        {
            DatInspectResult dat = Data.InspectDat(canonical);
            return new AssetReadResult(canonical, source, ext.TrimStart('.'), bytes.Length, IsBinary: true, Parsed: dat);
        }

        if (ext is ".dds" or ".smd" or ".fmt" or ".ast" or ".ogg" or ".bank" or ".bk2"
            || canonical.EndsWith(".dds.header", StringComparison.OrdinalIgnoreCase)
            || IsLikelyBinary(bytes, ext))
        {
            return new AssetReadResult(canonical, source, ext.TrimStart('.'), bytes.Length, IsBinary: true, Base64: Convert.ToBase64String(bytes));
        }

        string text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(bytes));
        object? parsed = ext switch
        {
            ".ot" or ".otc" or ".ao" or ".aoc" or ".it" or ".itc" => Obj.Inspect(canonical),
            ".geal" => Obj.InspectGeal(canonical),
            ".ui" => Ui.Inspect(canonical),
            _ when TerrainService.IsTerrainExtension(ext) => Terrain.Inspect(canonical),
            ".fxgraph" => FxGraphParser.ParseText(text),
            ".ffx" => ShaderNodeMerger.ParseBlocks(text, canonical),
            _ => null,
        };

        return new AssetReadResult(canonical, source, ext.TrimStart('.'), bytes.Length, IsBinary: false, Text: text, Parsed: parsed);
    }

    public AssetValidateResult ValidateAsset(string virtualPath)
    {
        string canonical = Workspace.NormalizeVirtualPath(virtualPath);
        byte[] bytes = Workspace.ReadBytes(canonical, out _);
        return ValidateBytes(canonical, bytes);
    }

    public SemanticDiff DiffAsset(string virtualPath, string? proposedText = null)
    {
        string canonical = Workspace.NormalizeVirtualPath(virtualPath);
        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        bool isBinary = ext is ".psg" or ".datc64" or ".datcl64" or ".dds" or ".smd" or ".fmt" or ".ast" or ".db";

        if (proposedText is not null)
        {
            string? before = Workspace.TryReadBytes(canonical, out byte[] currentBytes, out _)
                ? AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(currentBytes))
                : null;
            return SemanticDiffEngine.ComputeTextDiff(canonical, before, proposedText);
        }

        bool hasWorkspace = Workspace.WorkspaceFileExists(canonical);
        byte[]? wsBytes = hasWorkspace ? File.ReadAllBytes(Workspace.ResolveWorkspaceFullPath(canonical)) : null;
        bool hasStock = Workspace.TryReadStockBytes(canonical, out byte[] stockBytes);

        if (isBinary)
        {
            return SemanticDiffEngine.ComputeBinaryDiff(canonical, hasStock ? stockBytes : null, wsBytes);
        }

        string? stockText = hasStock ? AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(stockBytes)) : null;
        string? wsText = wsBytes is not null ? AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(wsBytes)) : null;
        return SemanticDiffEngine.ComputeTextDiff(canonical, stockText, wsText);
    }

    public AssetOperationResult<AssetReadResult> PatchAsset(string virtualPath, AssetPatchRequest request, bool dryRun = false)
    {
        string canonical = Workspace.NormalizeVirtualPath(virtualPath);
        string ext = Path.GetExtension(canonical).ToLowerInvariant();

        byte[]? beforeBytes = Workspace.TryReadBytes(canonical, out byte[] existing, out _) ? existing : null;
        byte[] newBytes;
        SemanticDiff diff;

        if (!string.IsNullOrEmpty(request.Base64))
        {
            try
            {
                newBytes = Convert.FromBase64String(request.Base64);
            }
            catch (FormatException ex)
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, $"Invalid base64 payload: {ex.Message}", inner: ex);
            }

            diff = SemanticDiffEngine.ComputeBinaryDiff(canonical, beforeBytes, newBytes);
        }
        else
        {
            string beforeText = beforeBytes is not null
                ? AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(beforeBytes))
                : string.Empty;

            string afterText;
            if (request.Text is not null)
            {
                afterText = request.Text;
            }
            else if (request.Find is not null)
            {
                if (request.Find.Length == 0)
                {
                    throw new EditorException(EditorErrorCodes.InvalidArgument, "'find' must not be empty.");
                }

                if (!beforeText.Contains(request.Find, StringComparison.Ordinal))
                {
                    return AssetOperationResult<AssetReadResult>.Failure(
                        EditorErrorCodes.NotFound,
                        $"Search text not found in '{canonical}'.",
                        dryRun: dryRun);
                }

                afterText = beforeText.Replace(request.Find, request.Replace ?? string.Empty, StringComparison.Ordinal);
            }
            else
            {
                throw new EditorException(EditorErrorCodes.InvalidArgument, "Patch requires 'text', 'base64', or 'find'+'replace'.");
            }

            newBytes = EncodeTextForPath(canonical, afterText);
            diff = SemanticDiffEngine.ComputeTextDiff(canonical, beforeText, afterText);
        }

        AssetValidateResult validation = ValidateBytes(canonical, newBytes);
        bool isBinary = ext is ".psg" or ".datc64" or ".datcl64" or ".dds" or ".smd" or ".fmt" or ".ast";
        var preview = new AssetReadResult(
            canonical,
            "workspace",
            ext.TrimStart('.'),
            newBytes.Length,
            isBinary,
            Text: isBinary ? null : AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(newBytes)),
            Base64: isBinary ? Convert.ToBase64String(newBytes) : null);

        return Session.CommitSingleFile(canonical, newBytes, "asset_patch", diff, validation.Diagnostics, preview, dryRun);
    }

    public AssetOperationResult<UndoRedoResult> Undo()
    {
        TransactionRecord rec = Session.Transactions.Undo(Workspace);
        var result = new UndoRedoResult(
            rec.Id,
            rec.Description,
            rec.Changes.Select(static c => c.VirtualPath).ToList(),
            Session.Transactions.UndoCount,
            Session.Transactions.RedoCount);
        return AssetOperationResult<UndoRedoResult>.Success(
            result,
            transactionId: rec.Id,
            mutated: result.RestoredPaths,
            diff: rec.Diff);
    }

    public AssetOperationResult<UndoRedoResult> Redo()
    {
        TransactionRecord rec = Session.Transactions.Redo(Workspace);
        var result = new UndoRedoResult(
            rec.Id,
            rec.Description,
            rec.Changes.Select(static c => c.VirtualPath).ToList(),
            Session.Transactions.UndoCount,
            Session.Transactions.RedoCount);
        return AssetOperationResult<UndoRedoResult>.Success(
            result,
            transactionId: rec.Id,
            mutated: result.RestoredPaths,
            diff: rec.Diff);
    }

    private static bool IsLikelyBinary(ReadOnlySpan<byte> bytes, string ext)
    {
        if (ext is ".header" or ".fnt" or ".ttf" or ".otf" or ".wav" or ".mp3" or ".fsb" or ".gpk"
            or ".bundle" or ".epk" or ".bin" or ".tgm" or ".tdt" or ".tgt" or ".png" or ".jpg" or ".webp" or ".bmp" or ".tga")
        {
            return true;
        }

        if (bytes.Length == 0)
        {
            return false;
        }

        // Preserve UTF-16 LE/BE text files (.ao, .ot, .it, etc.)
        if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
        {
            return false;
        }

        int sampleLen = Math.Min(bytes.Length, 2048);
        int controlCount = 0;
        for (int i = 0; i < sampleLen; i++)
        {
            byte b = bytes[i];
            if (b == 0)
            {
                return true;
            }

            if (b < 0x20 && b is not (0x09 or 0x0A or 0x0D))
            {
                controlCount++;
            }
        }

        return controlCount > (sampleLen / 20);
    }

    private static byte[] EncodeTextForPath(string canonical, string text)
    {
        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        if (ext is ".json" or ".txt" or ".cs" or ".sql" or ".md")
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(AssetTextEncoding.NormalizeToLf(text));
        }

        return AssetTextEncoding.EncodeForPath(canonical, text);
    }

    private static AssetValidateResult ValidateBytes(string canonical, byte[] bytes)
    {
        string ext = Path.GetExtension(canonical).ToLowerInvariant();
        string format = ext.TrimStart('.');
        var diags = new List<EditorDiagnostic>();

        try
        {
            switch (ext)
            {
                case ".psg":
                {
                    PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, canonical);
                    diags.AddRange(PassiveSkillGraphCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    break;
                }

                case ".ot":
                case ".otc":
                case ".ao":
                case ".aoc":
                case ".it":
                case ".itc":
                {
                    ObjFileDocument doc = ObjFileCodec.Instance.Parse(bytes, canonical);
                    diags.AddRange(ObjFileCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    break;
                }

                case ".geal":
                {
                    string gealText = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(bytes));
                    GealScript script = GealAstCodec.Parse(gealText);
                    diags.AddRange(GealAstCodec.Validate(script, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    break;
                }

                case ".ui":
                {
                    UiLayoutDocument doc = UiLayoutCodec.Instance.Parse(bytes, canonical);
                    diags.AddRange(UiLayoutCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    break;
                }

                case ".env":
                {
                    EnvFileDocument doc = EnvFileCodec.Instance.Parse(bytes, canonical);
                    diags.AddRange(EnvFileCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    break;
                }

                case ".dgr":
                case ".tgr":
                {
                    TerrainGraphDocument doc = TerrainGraphCodec.Instance.Parse(bytes, canonical);
                    diags.AddRange(TerrainGraphCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    break;
                }

                case ".arm":
                {
                    RoomFileDocument doc = RoomFileCodec.Instance.Parse(bytes, canonical);
                    diags.AddRange(RoomFileCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    break;
                }

                case ".tsi":
                {
                    TsiFileDocument doc = TsiFileCodec.Instance.Parse(bytes, canonical);
                    diags.AddRange(TsiFileCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    break;
                }

                case ".fxgraph":
                    diags.AddRange(ShaderAndModValidator.ValidateFxGraph(bytes, canonical));
                    break;

                case ".ffx":
                    diags.AddRange(ShaderAndModValidator.ValidateFfx(bytes, canonical));
                    break;

                case ".mat":
                    diags.AddRange(ShaderAndModValidator.ValidateMat(bytes, canonical));
                    break;

                case ".json":
                    diags.AddRange(ShaderAndModValidator.ValidateJsonModAsset(bytes, canonical));
                    break;

                case ".datc64":
                case ".datcl64":
                    _ = Dat64Table.Parse(bytes, ext == ".datcl64");
                    break;

                default:
                    if (TerrainLineCodec.SupportedExtensions.Contains(ext))
                    {
                        TerrainLineDocument doc = TerrainLineCodec.Instance.Parse(bytes, canonical);
                        diags.AddRange(TerrainLineCodec.Instance.Validate(doc, canonical).Select(d => EditorDiagnostic.FromAssetDiagnostic(d, canonical)));
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            diags.Add(new EditorDiagnostic("PARSE001", "error", canonical, "root", ex.Message));
        }

        return new AssetValidateResult(canonical, format, Valid: !diags.Any(static d => d.Severity == "error"), diags);
    }

    public void Dispose()
    {
        Session.Dispose();
    }
}
