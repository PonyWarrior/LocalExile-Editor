using System.Globalization;
using System.Runtime.InteropServices;

namespace LocalExile.Editor.Core.Tools;

public sealed record ExternalToolDescriptor(
    string Id,
    string BinaryName,
    string LicenseCategory,
    IReadOnlyList<string> SupportedExtensions,
    string WorkflowNotes);

public sealed record ExternalToolStatus(
    string Id,
    string BinaryName,
    string LicenseCategory,
    bool Available,
    string? ResolvedPath,
    IReadOnlyList<string> SupportedExtensions,
    string WorkflowNotes);

public sealed record ExternalToolsReport(
    IReadOnlyList<ExternalToolStatus> Tools,
    int AvailableCount,
    int TotalCount);

/// <summary>
/// Zero-GPL external CLI tool registry: probes <c>PATH</c> for optional external binaries
/// (<c>blender</c>, <c>vgmstream-cli</c>, <c>ffmpeg</c>, <c>ffprobe</c>) without linking any GPL code,
/// and builds safe argument lists for <c>.smd</c>/<c>.sm</c>/<c>.ast</c>/<c>.tgm</c>/<c>.bank</c>/<c>.bk2</c> workflows.
/// </summary>
public sealed class ExternalToolRegistry
{
    public static readonly IReadOnlyList<ExternalToolDescriptor> KnownTools =
    [
        new(
            Id: "blender",
            BinaryName: "blender",
            LicenseCategory: "GPLv3 (external CLI bridge only)",
            SupportedExtensions: [".smd", ".sm", ".fmt", ".ast", ".tgm", ".glb"],
            WorkflowNotes: "External 3D authoring bridge via .glb interchange (PoeToGlbExporter / GlbToSmdConverter)."),
        new(
            Id: "vgmstream-cli",
            BinaryName: "vgmstream-cli",
            LicenseCategory: "ISC/MIT (external CLI bridge)",
            SupportedExtensions: [".bank"],
            WorkflowNotes: "Audition and decode FMOD Studio .bank (FSB5) audio subsongs to WAV."),
        new(
            Id: "ffmpeg",
            BinaryName: "ffmpeg",
            LicenseCategory: "LGPL/GPL (external CLI bridge only)",
            SupportedExtensions: [".ogg", ".wav", ".mp3", ".flac", ".bk2"],
            WorkflowNotes: "Transcode replacement audio to Ogg Vorbis and inspect/extract video frames."),
        new(
            Id: "ffprobe",
            BinaryName: "ffprobe",
            LicenseCategory: "LGPL/GPL (external CLI bridge only)",
            SupportedExtensions: [".ogg", ".bank", ".bk2"],
            WorkflowNotes: "Probe duration, codec, channels, and stream metadata for audio/video assets."),
    ];

    private readonly IReadOnlyList<string>? _customSearchPaths;

    public ExternalToolRegistry(IEnumerable<string>? customSearchPaths = null)
    {
        _customSearchPaths = customSearchPaths?
            .Select(static p => p.Trim().Trim('"'))
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .ToList();
    }

    public ExternalToolsReport DetectAll()
    {
        var statuses = new List<ExternalToolStatus>(KnownTools.Count);
        foreach (ExternalToolDescriptor tool in KnownTools)
        {
            string? resolved = ResolveBinaryOnPath(tool.BinaryName);
            statuses.Add(new ExternalToolStatus(
                tool.Id,
                tool.BinaryName,
                tool.LicenseCategory,
                Available: resolved is not null,
                ResolvedPath: resolved,
                tool.SupportedExtensions,
                tool.WorkflowNotes));
        }

        int available = statuses.Count(static s => s.Available);
        return new ExternalToolsReport(statuses, available, statuses.Count);
    }

    public ExternalToolStatus? Detect(string toolId)
    {
        ExternalToolDescriptor? desc = KnownTools.FirstOrDefault(t => string.Equals(t.Id, toolId, StringComparison.OrdinalIgnoreCase));
        if (desc is null)
        {
            return null;
        }

        string? resolved = ResolveBinaryOnPath(desc.BinaryName);
        return new ExternalToolStatus(
            desc.Id,
            desc.BinaryName,
            desc.LicenseCategory,
            Available: resolved is not null,
            ResolvedPath: resolved,
            desc.SupportedExtensions,
            desc.WorkflowNotes);
    }

    /// <summary>Builds Blender CLI arguments for opening/processing an exported <c>.glb</c> (from <c>.smd</c>/<c>.sm</c>/<c>.ast</c>/<c>.tgm</c>).</summary>
    public static IReadOnlyList<string> BuildBlenderGlbArgs(string glbPath, string? pythonScriptPath = null, bool background = false)
    {
        ValidateCliPath(glbPath, nameof(glbPath), allowControlChars: true);
        var args = new List<string>();
        if (background)
        {
            args.Add("--background");
        }

        if (!string.IsNullOrWhiteSpace(pythonScriptPath))
        {
            ValidateCliPath(pythonScriptPath, nameof(pythonScriptPath));
            args.Add("--python");
            args.Add(pythonScriptPath);
            args.Add("--");
            args.Add(glbPath);
        }
        else
        {
            args.Add("--python-expr");
            args.Add($"import bpy; bpy.ops.import_scene.gltf(filepath={EscapePythonString(glbPath)})");
        }

        return args;
    }

    /// <summary>Builds <c>vgmstream-cli</c> arguments to decode an FMOD <c>.bank</c> subsong to WAV.</summary>
    public static IReadOnlyList<string> BuildVgmstreamDecodeArgs(string bankPath, string outputWavPath, int? subsongIndex = null)
    {
        ValidateCliPath(bankPath, nameof(bankPath));
        ValidateCliPath(outputWavPath, nameof(outputWavPath));
        var args = new List<string>();
        if (subsongIndex.HasValue && subsongIndex.Value > 0)
        {
            args.Add("-s");
            args.Add(subsongIndex.Value.ToString(CultureInfo.InvariantCulture));
        }

        args.Add("-o");
        args.Add(outputWavPath);
        args.Add(bankPath);
        return args;
    }

    /// <summary>Builds <c>ffmpeg</c> arguments to transcode an audio asset to Ogg Vorbis.</summary>
    public static IReadOnlyList<string> BuildFfmpegTranscodeToOggArgs(string inputPath, string outputOggPath, int quality = 5)
    {
        ValidateLocalMediaPath(inputPath, nameof(inputPath));
        ValidateLocalMediaPath(outputOggPath, nameof(outputOggPath));
        int clampedQuality = Math.Clamp(quality, 0, 10);
        return
        [
            "-y",
            "-protocol_whitelist", "file",
            "-i", inputPath,
            "-c:a", "libvorbis",
            "-q:a", clampedQuality.ToString(CultureInfo.InvariantCulture),
            outputOggPath,
        ];
    }

    /// <summary>Builds <c>ffprobe</c> arguments to inspect <c>.ogg</c>/<c>.bank</c>/<c>.bk2</c> stream metadata as JSON.</summary>
    public static IReadOnlyList<string> BuildFfprobeInspectArgs(string mediaPath)
    {
        ValidateLocalMediaPath(mediaPath, nameof(mediaPath));
        return
        [
            "-v", "error",
            "-protocol_whitelist", "file",
            "-print_format", "json",
            "-show_format",
            "-show_streams",
            mediaPath,
        ];
    }

    private string? ResolveBinaryOnPath(string binaryName)
    {
        IEnumerable<string> dirs = _customSearchPaths ?? GetEnvironmentPathDirectories();
        string[] extensions = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? GetWindowsPathExtensions()
            : [string.Empty];

        foreach (string dir in dirs)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            {
                continue;
            }

            foreach (string ext in extensions)
            {
                string candidate = Path.Combine(dir, binaryName + ext);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> GetEnvironmentPathDirectories()
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return [];
        }

        return pathEnv
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static p => p.Trim('"'))
            .Where(static p => !string.IsNullOrWhiteSpace(p));
    }

    private static string[] GetWindowsPathExtensions()
    {
        string? pathext = Environment.GetEnvironmentVariable("PATHEXT");
        if (string.IsNullOrWhiteSpace(pathext))
        {
            return [".exe", ".cmd", ".bat", string.Empty];
        }

        var list = pathext.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        list.Add(string.Empty);
        return list.ToArray();
    }

    private static void ValidateCliPath(string path, string paramName, bool allowControlChars = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, paramName);
        if (path.TrimStart().StartsWith('-'))
        {
            throw new ArgumentException($"Path '{path}' must not start with '-' (option injection guard).", paramName);
        }

        if (!allowControlChars && (path.IndexOf('\0') >= 0 || path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0))
        {
            throw new ArgumentException("Path must not contain NUL or newline characters.", paramName);
        }
    }

    private static void ValidateLocalMediaPath(string path, string paramName)
    {
        ValidateCliPath(path, paramName);
        if (path.Contains("://", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Protocol URLs are forbidden in local media path: '{path}'.", paramName);
        }

        int colonIdx = path.IndexOf(':');
        if (colonIdx > 1)
        {
            int slashIdx = path.IndexOfAny(['/', '\\']);
            if (slashIdx < 0 || colonIdx < slashIdx)
            {
                throw new ArgumentException($"Protocol specifiers are forbidden in local media path: '{path}'.", paramName);
            }
        }
    }

    private static string EscapePythonString(string value)
        => "\"" + value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal)
            .Replace("\0", "\\x00", StringComparison.Ordinal)
            + "\"";
}
