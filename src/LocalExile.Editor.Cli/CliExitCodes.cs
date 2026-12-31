using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Cli;

/// <summary>
/// Deterministic process exit codes mapped 1:1 to <see cref="EditorErrorCodes"/>
/// for reliable non-interactive scripting and CI pipelines.
/// </summary>
public static class CliExitCodes
{
    public const int Ok = 0;
    public const int InternalError = 1;
    public const int InvalidArgument = 2;
    public const int NotFound = 3;
    public const int ValidationFailed = 4;
    public const int ReadOnlyMode = 5;
    public const int PathOutsideWorkspace = 6;
    public const int SqlUnsafe = 7;
    public const int UnsupportedFormat = 8;
    public const int Conflict = 9;

    public static int FromErrorCode(string? errorCode) => errorCode switch
    {
        null or "" => Ok,
        EditorErrorCodes.InvalidArgument => InvalidArgument,
        EditorErrorCodes.NotFound => NotFound,
        EditorErrorCodes.ValidationFailed => ValidationFailed,
        EditorErrorCodes.ReadOnlyMode => ReadOnlyMode,
        EditorErrorCodes.PathOutsideWorkspace => PathOutsideWorkspace,
        EditorErrorCodes.SqlUnsafe => SqlUnsafe,
        EditorErrorCodes.UnsupportedFormat => UnsupportedFormat,
        EditorErrorCodes.Conflict => Conflict,
        EditorErrorCodes.InternalError => InternalError,
        _ => InternalError,
    };
}
