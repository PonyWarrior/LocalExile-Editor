using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Core.Workspace;

/// <summary>
/// Centralized input and virtual path sanitization helpers shared across Core services,
/// Avalonia GUI ViewModels, and MCP tools.
/// </summary>
public static class InputSanitizer
{
    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Returns true if <paramref name="segment"/> is a Windows reserved device name
    /// (<c>CON</c>, <c>PRN</c>, <c>AUX</c>, <c>NUL</c>, <c>COM1</c>–<c>COM9</c>, <c>LPT1</c>–<c>LPT9</c>),
    /// with or without an extension (e.g. <c>CON.txt</c>, <c>COM1.tar.gz</c>).
    /// </summary>
    public static bool IsReservedWindowsDeviceName(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return false;
        }

        string trimmed = segment.TrimEnd(' ', '.');
        int dotIndex = trimmed.IndexOf('.');
        string baseName = dotIndex >= 0 ? trimmed[..dotIndex] : trimmed;
        return ReservedWindowsDeviceNames.Contains(baseName);
    }

    /// <summary>
    /// Returns true if <paramref name="value"/> contains a NUL byte (<c>\0</c>) or any ASCII control
    /// character (<c>&lt; 0x20</c>) other than <c>\r</c>, <c>\n</c>, and <c>\t</c>.
    /// </summary>
    public static bool ContainsUnexpectedControlChars(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (ch == '\0')
            {
                return true;
            }

            if (ch < 0x20 && ch is not ('\r' or '\n' or '\t'))
            {
                return true;
            }
        }

        return false;
    }

    public static void EnsureValidTextValue(string? value, string fieldName)
    {
        if (ContainsUnexpectedControlChars(value))
        {
            throw new EditorException(
                EditorErrorCodes.InvalidArgument,
                $"'{fieldName}' contains NUL or unexpected ASCII control characters.");
        }
    }

    public static string EnsureRequiredId(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"'{fieldName}' must not be empty or whitespace.");
        }

        EnsureValidTextValue(value, fieldName);
        return value.Trim();
    }

    public static double EnsureFinite(double value, string fieldName)
    {
        if (!double.IsFinite(value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"'{fieldName}' must be a finite number (NaN/Infinity is not allowed).");
        }

        return value;
    }

    public static float EnsureFinite(float value, string fieldName)
    {
        if (!float.IsFinite(value))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, $"'{fieldName}' must be a finite number (NaN/Infinity is not allowed).");
        }

        return value;
    }
}
