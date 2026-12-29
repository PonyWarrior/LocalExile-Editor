using System.Text.Json.Serialization;
using LocalExile.Client.AssetPipeline.Codecs;

namespace LocalExile.Editor.Core.Diagnostics;

public static class EditorErrorCodes
{
    public const string ReadOnlyMode = "ERR_READ_ONLY_MODE";
    public const string PathOutsideWorkspace = "ERR_PATH_OUTSIDE_WORKSPACE";
    public const string ValidationFailed = "ERR_VALIDATION_FAILED";
    public const string NotFound = "ERR_NOT_FOUND";
    public const string SqlUnsafe = "ERR_SQL_UNSAFE";
    public const string InvalidArgument = "ERR_INVALID_ARGUMENT";
    public const string UnsupportedFormat = "ERR_UNSUPPORTED_FORMAT";
    public const string Conflict = "ERR_CONFLICT";
    public const string InternalError = "ERR_INTERNAL";
}

public sealed record EditorDiagnostic(
    string Code,
    string Severity,
    string AssetPath,
    string Location,
    string Message,
    string? SuggestedFix = null)
{
    public static EditorDiagnostic FromAssetDiagnostic(AssetDiagnostic d, string fallbackAssetPath)
        => new(
            d.Code,
            d.Severity switch
            {
                AssetDiagnosticSeverity.Error => "error",
                AssetDiagnosticSeverity.Warning => "warning",
                _ => "info",
            },
            d.AssetPath ?? fallbackAssetPath,
            d.Location ?? "root",
            d.Message,
            d.SuggestedFix);
}

public sealed class EditorException : Exception
{
    public string ErrorCode { get; }
    public IReadOnlyList<EditorDiagnostic> Diagnostics { get; }

    public EditorException(string errorCode, string message, IReadOnlyList<EditorDiagnostic>? diagnostics = null, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
        Diagnostics = diagnostics ?? [];
    }
}

public sealed record SemanticDiffEntry(
    string Kind,
    string Path,
    string? Before = null,
    string? After = null);

public sealed record SemanticDiff(
    string Summary,
    IReadOnlyList<SemanticDiffEntry> Changes);

public interface IAssetOperationResult
{
    bool Ok { get; }
}

public sealed record AssetOperationResult<T>(
    bool Ok,
    T? Data = default,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? TransactionId = null,
    bool DryRun = false,
    IReadOnlyList<string>? Mutated = null,
    SemanticDiff? Diff = null,
    IReadOnlyList<EditorDiagnostic>? Diagnostics = null) : IAssetOperationResult
{
    [JsonIgnore]
    public bool HasErrors => Diagnostics is not null && Diagnostics.Any(static d => d.Severity == "error");

    public static AssetOperationResult<T> Success(
        T data,
        string? transactionId = null,
        bool dryRun = false,
        IReadOnlyList<string>? mutated = null,
        SemanticDiff? diff = null,
        IReadOnlyList<EditorDiagnostic>? diagnostics = null)
        => new(
            Ok: true,
            Data: data,
            TransactionId: transactionId,
            DryRun: dryRun,
            Mutated: mutated ?? [],
            Diff: diff,
            Diagnostics: diagnostics ?? []);

    public static AssetOperationResult<T> Failure(
        string errorCode,
        string message,
        IReadOnlyList<EditorDiagnostic>? diagnostics = null,
        bool dryRun = false,
        SemanticDiff? diff = null)
        => new(
            Ok: false,
            ErrorCode: errorCode,
            ErrorMessage: message,
            DryRun: dryRun,
            Mutated: [],
            Diff: diff,
            Diagnostics: diagnostics ?? []);
}
