using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record ModPackageRequest(
    string Id,
    string Name,
    string Version,
    string Author,
    string Description,
    string MinClientVersion,
    string OutputDirectory,
    bool CreateZip = false,
    bool ConvertDatToPatchJson = true,
    string? ServerDbPath = null);

public sealed record ModPackageResult(
    bool Ok,
    bool BlockedByPreflight,
    string? OutputFolderPath,
    string? ZipFilePath,
    int PackagedAssetCount,
    int DatPatchTableCount,
    string? ModJson,
    IReadOnlyList<PreflightIssue> PreflightErrors,
    string Summary,
    IReadOnlyList<PreflightIssue>? Warnings = null);

/// <summary>
/// One-click packager that validates the workspace with <see cref="WorkspacePreflightService"/>,
/// emits a LocalExile-compatible <c>mod.json</c> + overlay folder or <c>.zip</c>, optionally converts
/// modified <c>.datc64</c> tables into minimal <c>.datpatch.json</c> patches, and always excludes
/// <c>.le-editor-history/</c> and <c>.le-editor-snapshots/</c>.
/// </summary>
public sealed class ModPackagerService
{
    private static readonly Regex SemverRegex = new(
        @"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions WriteJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly EditorWorkspace _workspace;
    private readonly WorkspacePreflightService _preflight;
    private readonly DatPatchExportService _datPatchExport;

    public ModPackagerService(
        EditorWorkspace workspace,
        WorkspacePreflightService preflight,
        DatPatchExportService datPatchExport)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        _preflight = preflight ?? throw new ArgumentNullException(nameof(preflight));
        _datPatchExport = datPatchExport ?? throw new ArgumentNullException(nameof(datPatchExport));
    }

    public ModPackageResult PackageMod(ModPackageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        string modId = SanitizeModId(request.Id);
        if (string.IsNullOrWhiteSpace(modId))
        {
            return new ModPackageResult(
                Ok: false,
                BlockedByPreflight: false,
                OutputFolderPath: null,
                ZipFilePath: null,
                PackagedAssetCount: 0,
                DatPatchTableCount: 0,
                ModJson: null,
                PreflightErrors: [],
                Summary: "Mod ID must contain at least one letter or digit.");
        }

        string name = string.IsNullOrWhiteSpace(request.Name) ? modId : request.Name.Trim();
        string version = string.IsNullOrWhiteSpace(request.Version) ? "1.0.0" : request.Version.Trim();
        var warnings = new List<PreflightIssue>();
        if (!SemverRegex.IsMatch(version))
        {
            warnings.Add(new PreflightIssue(
                "mod.json",
                "warning",
                $"PKG_INVALID_VERSION: Mod version '{version}' is not valid semver (expected X.Y.Z[-prerelease][+build])."));
        }

        string author = string.IsNullOrWhiteSpace(request.Author) ? "Modder" : request.Author.Trim();
        string description = (request.Description ?? string.Empty).Trim();
        string minClientVersion = string.IsNullOrWhiteSpace(request.MinClientVersion) ? "0.5.0" : request.MinClientVersion.Trim();

        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
        {
            return new ModPackageResult(
                Ok: false,
                BlockedByPreflight: false,
                OutputFolderPath: null,
                ZipFilePath: null,
                PackagedAssetCount: 0,
                DatPatchTableCount: 0,
                ModJson: null,
                PreflightErrors: [],
                Summary: "Output directory is required.");
        }

        // 1. Run M1 WorkspacePreflightService and block packaging on blocking errors.
        PreflightReport preflightReport = _preflight.ValidateWorkspace(request.ServerDbPath);
        if (!preflightReport.Ok)
        {
            return new ModPackageResult(
                Ok: false,
                BlockedByPreflight: true,
                OutputFolderPath: null,
                ZipFilePath: null,
                PackagedAssetCount: 0,
                DatPatchTableCount: 0,
                ModJson: null,
                PreflightErrors: preflightReport.Errors,
                Summary: $"Packaging blocked by {preflightReport.Errors.Count} preflight validation error(s). Fix or revert broken overrides first.");
        }

        // 2. Collect workspace overrides, explicitly excluding internal editor metadata directories.
        IReadOnlyList<WorkspaceFileEntry> overrides = _workspace
            .ListFiles(limit: 5000, includeStock: false)
            .Where(static f => !IsExcludedFromPackage(f.VirtualPath))
            .ToList();

        string outputRoot = Path.GetFullPath(request.OutputDirectory);
        Directory.CreateDirectory(outputRoot);

        string stagingFolder = Path.Combine(outputRoot, modId);
        if (Directory.Exists(stagingFolder))
        {
            Directory.Delete(stagingFolder, recursive: true);
        }

        Directory.CreateDirectory(stagingFolder);

        var packagedAssets = new List<string>();
        var datPatchPaths = new List<string>();
        var convertedDatPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contentRegistries = new List<object>();
        int datPatchTableCount = 0;

        // 3. Optional .datc64 -> minimal LECE .datpatch.json conversion.
        // Skip LECE offline-only content-registry tables (NC028, e.g. PassiveSkills) so
        // Waypoint validation passes and raw .datc64 overlays stay in nativeClient.replaces.
        if (request.ConvertDatToPatchJson)
        {
            DatPatchBundleExportResult patchBundle = _datPatchExport.ExportAllModifiedTables(modId);
            if (patchBundle.TableCount > 0)
            {
                var supportedTables = new Dictionary<string, DatTablePatch>(StringComparer.OrdinalIgnoreCase);

                foreach (DatPatchTableExportResult tbl in patchBundle.Tables)
                {
                    if (tbl.Document is null || !tbl.Document.Tables.TryGetValue(tbl.TableName, out DatTablePatch? patch))
                    {
                        continue;
                    }

                    if (!DatPatchExportService.IsWaypointDatPatchSupported(tbl.TableName))
                    {
                        warnings.Add(new PreflightIssue(
                            tbl.VirtualPath,
                            "warning",
                            $"PKG_DATPATCH_NC028_SKIPPED: Content registry table '{tbl.TableName}' is offline-only in LECE (NC028) and cannot be installed by Waypoint via .datpatch.json; keeping raw overlay '{tbl.VirtualPath}' in nativeClient.replaces."));
                        continue;
                    }

                    supportedTables[tbl.TableName] = patch;
                    convertedDatPaths.Add(tbl.VirtualPath);
                }

                if (supportedTables.Count > 0)
                {
                    var filteredDoc = new DatPatchDocument
                    {
                        SchemaVersion = DatPatchDocument.CurrentSchemaVersion,
                        ModId = patchBundle.ModId,
                        Tables = supportedTables,
                    };

                    string patchRelPath = $"client/patches/{modId}.datpatch.json";
                    string patchFullPath = Path.Combine(stagingFolder, patchRelPath.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(patchFullPath)!);
                    File.WriteAllText(patchFullPath, filteredDoc.ToJson(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                    datPatchPaths.Add(patchRelPath);
                    datPatchTableCount = supportedTables.Count;

                    foreach (KeyValuePair<string, DatTablePatch> kv in supportedTables)
                    {
                        foreach (DatAppendEntry app in kv.Value.Append)
                        {
                            contentRegistries.Add(new
                            {
                                table = kv.Key,
                                entryId = app.Key,
                                mode = "append",
                            });
                        }
                    }
                }
            }
        }

        // 4. Copy remaining overlay assets into client/<virtualPath>.
        // LECE t=0 startup overlay only pre-indexes client/, files/, and .merged-cache/.
        foreach (WorkspaceFileEntry entry in overrides)
        {
            if (convertedDatPaths.Contains(entry.VirtualPath))
            {
                continue;
            }

            // Skip top-level mod.json from workspace so we emit the generated manifest cleanly.
            if (string.Equals(entry.VirtualPath, "mod.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string srcFull = _workspace.ResolveWorkspaceFullPath(entry.VirtualPath);
            if (!File.Exists(srcFull))
            {
                continue;
            }

            string dstFull = Path.Combine(
                stagingFolder,
                "client",
                entry.VirtualPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dstFull)!);
            File.Copy(srcFull, dstFull, overwrite: true);
            packagedAssets.Add(entry.VirtualPath);
        }

        // 5. Emit mod.json manifest.
        // Declare every non-namespaced overlay file in nativeClient.replaces so LECE nativemods.exe
        // passes PAY003 without triggering PAY004 warnings on Mods/<id>/ paths.
        List<string> replacesPaths = packagedAssets
            .Where(p => !IsModNamespacedPath(p, modId))
            .ToList();

        var manifest = new
        {
            id = modId,
            name,
            version,
            author,
            description,
            minClientVersion,
            compatibleClientVersions = new[] { minClientVersion },
            enabled = true,
            assets = packagedAssets,
            datPatches = datPatchPaths,
            nativeClient = new
            {
                required = false,
                payloadDir = "client",
                overlays = packagedAssets,
                replaces = replacesPaths,
                patches = datPatchPaths,
                contentRegistries,
            },
        };

        string modJson = JsonSerializer.Serialize(manifest, WriteJsonOptions);
        File.WriteAllText(
            Path.Combine(stagingFolder, "mod.json"),
            modJson,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        // 6. Optional .zip packaging.
        string? zipPath = null;
        if (request.CreateZip)
        {
            string safeVer = SanitizeFileSegment(version);
            zipPath = Path.Combine(outputRoot, $"{modId}-{safeVer}.zip");
            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }

            ZipFile.CreateFromDirectory(stagingFolder, zipPath, CompressionLevel.Optimal, includeBaseDirectory: true);
        }

        string destSummary = zipPath is not null
            ? $"Packaged mod '{name}' ({modId} v{version}) -> {zipPath} ({packagedAssets.Count} overlay asset(s), {datPatchTableCount} .datpatch table(s))."
            : $"Packaged mod '{name}' ({modId} v{version}) -> {stagingFolder} ({packagedAssets.Count} overlay asset(s), {datPatchTableCount} .datpatch table(s)).";
        if (warnings.Count > 0)
        {
            destSummary += $" Warning: {string.Join(" ", warnings.Select(static w => w.Message))}";
        }

        return new ModPackageResult(
            Ok: true,
            BlockedByPreflight: false,
            OutputFolderPath: stagingFolder,
            ZipFilePath: zipPath,
            PackagedAssetCount: packagedAssets.Count,
            DatPatchTableCount: datPatchTableCount,
            ModJson: modJson,
            PreflightErrors: [],
            Summary: destSummary,
            Warnings: warnings);
    }

    internal static bool IsExcludedFromPackage(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            return true;
        }

        string normalized = virtualPath.Replace('\\', '/');
        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg.Equals(EditorWorkspace.HistoryDirectoryName, StringComparison.OrdinalIgnoreCase)
                || seg.Equals(EditorWorkspace.SnapshotsDirectoryName, StringComparison.OrdinalIgnoreCase)
                || seg.Equals(".le-editor", StringComparison.OrdinalIgnoreCase)
                || seg.Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return normalized.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains(".tmp.", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsModNamespacedPath(string virtualPath, string modId)
    {
        string normalized = virtualPath.Replace('\\', '/').Trim().TrimStart('/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

        var allowedNamespaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { modId };
        int dash = modId.LastIndexOf('-');
        if (dash >= 0 && dash + 1 < modId.Length)
        {
            allowedNamespaces.Add(modId[(dash + 1)..]);
        }

        for (int i = 0; i < parts.Length - 2; i++)
        {
            if (parts[i].Equals("mods", StringComparison.OrdinalIgnoreCase)
                && allowedNamespaces.Contains(parts[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static string SanitizeModId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
            else if (char.IsWhiteSpace(c))
            {
                sb.Append('-');
            }
        }

        return sb.ToString().Trim('-', '.');
    }

    private static string SanitizeFileSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }

        return sb.Length > 0 ? sb.ToString() : "1.0.0";
    }
}
