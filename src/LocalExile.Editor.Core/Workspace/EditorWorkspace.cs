using System.Text;
using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Dat64;
using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.Core.Workspace;

public sealed record WorkspaceFileEntry(
    string VirtualPath,
    string Source,
    long SizeBytes,
    string Extension)
{
    public string DisplayFileName
    {
        get
        {
            if (string.IsNullOrEmpty(VirtualPath))
            {
                return string.Empty;
            }

            int slash = VirtualPath.LastIndexOf('/');
            return slash >= 0 && slash < VirtualPath.Length - 1
                ? VirtualPath[(slash + 1)..]
                : VirtualPath;
        }
    }

    public string DisplayDirectory
    {
        get
        {
            if (string.IsNullOrEmpty(VirtualPath))
            {
                return string.Empty;
            }

            int slash = VirtualPath.LastIndexOf('/');
            return slash > 0 ? VirtualPath[..slash] : string.Empty;
        }
    }

    public bool HasDisplayDirectory => !string.IsNullOrEmpty(DisplayDirectory);
}

public sealed record WorkspaceSearchHit(
    string VirtualPath,
    string Source,
    string MatchKind,
    int? LineNumber = null,
    string? Snippet = null);

/// <summary>
/// Layered workspace VFS: writable mod/project directory overlaid over an optional read-only stock
/// <c>Bundles2</c> / <c>Content.ggpk</c> archive, enforcing strict path confinement and atomic writes with <c>.bak</c> rollback.
/// </summary>
public sealed class EditorWorkspace : IDisposable
{
    public const long MaxReadBytes = 64L * 1024 * 1024;
    public const string HistoryDirectoryName = ".le-editor-history";
    public const string SnapshotsDirectoryName = ".le-editor-snapshots";

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly IGameArchiveReader? _stockArchive;
    private readonly string _rootWithSeparator;

    public string WorkspaceRoot { get; }
    public string? BundlesRoot { get; }
    public bool AllowWrites { get; }
    public bool HasStockArchive => _stockArchive is not null;

    public EditorWorkspace(string workspaceRoot, string? bundlesRoot = null, bool allowWrites = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        WorkspaceRoot = Path.GetFullPath(workspaceRoot);
        Directory.CreateDirectory(WorkspaceRoot);
        _rootWithSeparator = WorkspaceRoot.EndsWith(Path.DirectorySeparatorChar)
            ? WorkspaceRoot
            : WorkspaceRoot + Path.DirectorySeparatorChar;
        AllowWrites = allowWrites;

        if (!string.IsNullOrWhiteSpace(bundlesRoot))
        {
            BundlesRoot = ResolveBundlesRoot(bundlesRoot);
            try
            {
                _stockArchive = GameArchiveReader.Open(BundlesRoot);
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidOperationException
                                       && ex is not FileNotFoundException
                                       && ex is not DirectoryNotFoundException)
            {
                throw WrapStockArchiveException(ex, BundlesRoot);
            }
        }
    }

    public EditorWorkspace(string workspaceRoot, IGameArchiveReader? stockArchive, bool allowWrites = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRoot);
        WorkspaceRoot = Path.GetFullPath(workspaceRoot);
        Directory.CreateDirectory(WorkspaceRoot);
        _rootWithSeparator = WorkspaceRoot.EndsWith(Path.DirectorySeparatorChar)
            ? WorkspaceRoot
            : WorkspaceRoot + Path.DirectorySeparatorChar;
        AllowWrites = allowWrites;
        _stockArchive = stockArchive;
    }

    /// <summary>
    /// Validates and canonicalizes a virtual path, rejecting traversal (<c>..</c>), drive letters,
    /// absolute paths, NUL/control chars, and symlinks escaping <see cref="WorkspaceRoot"/>.
    /// </summary>
    public string NormalizeVirtualPath(string virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath))
        {
            throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, "Asset path must not be empty.");
        }

        if (virtualPath.IndexOf('\0') >= 0 || virtualPath.Any(char.IsControl))
        {
            throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, $"Asset path contains invalid control characters: '{virtualPath}'.");
        }

        string raw = virtualPath.Replace('\\', '/');
        if (OperatingSystem.IsWindows() && (raw.EndsWith('.') || raw.EndsWith(' ')))
        {
            throw new EditorException(
                EditorErrorCodes.PathOutsideWorkspace,
                $"Trailing dot or space in path segment is forbidden on Windows: '{virtualPath}'.");
        }

        string normalized = raw.Trim();
        if (normalized.StartsWith('/') || normalized.Contains(':') || Path.IsPathRooted(virtualPath))
        {
            throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, $"Absolute or rooted path is forbidden: '{virtualPath}'.");
        }

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, "Asset path must not be empty.");
        }

        foreach (string seg in segments)
        {
            if (seg is "." or "..")
            {
                throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, $"Path traversal segment '{seg}' is forbidden: '{virtualPath}'.");
            }

            if (seg.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || seg.Equals(".le-editor", StringComparison.OrdinalIgnoreCase)
                || seg.Equals(HistoryDirectoryName, StringComparison.OrdinalIgnoreCase)
                || seg.Equals(SnapshotsDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, $"Internal metadata path segment '{seg}' is forbidden: '{virtualPath}'.");
            }

            if (InputSanitizer.IsReservedWindowsDeviceName(seg))
            {
                throw new EditorException(
                    EditorErrorCodes.PathOutsideWorkspace,
                    $"Reserved Windows device name '{seg}' is forbidden in path: '{virtualPath}'.");
            }

            if (OperatingSystem.IsWindows() && (seg.EndsWith('.') || seg.EndsWith(' ')))
            {
                throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, $"Trailing dot or space in path segment '{seg}' is forbidden on Windows: '{virtualPath}'.");
            }
        }

        string canonical = string.Join('/', segments);
        if (IsInternalMetadataPath(canonical))
        {
            throw new EditorException(EditorErrorCodes.PathOutsideWorkspace, $"Internal metadata path is forbidden: '{virtualPath}'.");
        }

        _ = ResolveWorkspaceFullPath(canonical);
        return canonical;
    }

    public string ResolveWorkspaceFullPath(string canonicalVirtualPath)
    {
        string combined = Path.Combine(WorkspaceRoot, canonicalVirtualPath.Replace('/', Path.DirectorySeparatorChar));
        string full = Path.GetFullPath(combined);

        if (!full.StartsWith(_rootWithSeparator, PathComparison))
        {
            throw new EditorException(
                EditorErrorCodes.PathOutsideWorkspace,
                $"Resolved path escapes workspace root: '{canonicalVirtualPath}'.");
        }

        // Reject reparse points / symlinks escaping the workspace root or entering forbidden metadata paths.
        string? cursor = full;
        while (!string.IsNullOrEmpty(cursor) && cursor.StartsWith(_rootWithSeparator, PathComparison))
        {
            FileSystemInfo fsi = Directory.Exists(cursor) ? new DirectoryInfo(cursor) : new FileInfo(cursor);
            string? linkTarget = fsi.LinkTarget;
            if (linkTarget is not null)
            {
                string parentDir = Path.GetDirectoryName(cursor) ?? WorkspaceRoot;
                string? resolved = null;
                try
                {
                    resolved = fsi.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                }
                catch (IOException)
                {
                    // Dangling or cyclic symlink; fall back to resolving linkTarget against parentDir.
                }

                string target = resolved is not null
                    ? Path.GetFullPath(resolved)
                    : Path.GetFullPath(linkTarget, parentDir);

                if (!IsInsideOrEqualWorkspace(target))
                {
                    throw new EditorException(
                        EditorErrorCodes.PathOutsideWorkspace,
                        $"Symlink target escapes workspace root: '{canonicalVirtualPath}'.");
                }

                string relTarget = Path.GetRelativePath(WorkspaceRoot, target).Replace('\\', '/');
                if (IsInternalMetadataPath(relTarget))
                {
                    throw new EditorException(
                        EditorErrorCodes.PathOutsideWorkspace,
                        $"Symlink target enters forbidden metadata path: '{canonicalVirtualPath}'.");
                }
            }
            else if (fsi.Exists && fsi.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new EditorException(
                    EditorErrorCodes.PathOutsideWorkspace,
                    $"Reparse point is forbidden in workspace path: '{canonicalVirtualPath}'.");
            }

            cursor = Path.GetDirectoryName(cursor);
        }

        return full;
    }

    private bool IsInsideOrEqualWorkspace(string fullPath)
        => fullPath.StartsWith(_rootWithSeparator, PathComparison)
           || string.Equals(fullPath, WorkspaceRoot, PathComparison);

    public bool WorkspaceFileExists(string virtualPath)
    {
        string canonical = NormalizeVirtualPath(virtualPath);
        return File.Exists(ResolveWorkspaceFullPath(canonical));
    }

    public bool StockFileExists(string virtualPath)
    {
        string canonical = NormalizeVirtualPath(virtualPath);
        if (_stockArchive?.FileExists(canonical) ?? false)
        {
            return true;
        }

        return TryResolveLooseFmodPath(canonical, out _);
    }

    public bool Exists(string virtualPath)
    {
        string canonical = NormalizeVirtualPath(virtualPath);
        if (File.Exists(ResolveWorkspaceFullPath(canonical)))
        {
            return true;
        }

        if (_stockArchive?.FileExists(canonical) ?? false)
        {
            return true;
        }

        return TryResolveLooseFmodPath(canonical, out _);
    }

    public bool TryReadBytes(string virtualPath, out byte[] data, out string source)
    {
        string canonical = NormalizeVirtualPath(virtualPath);
        string full = ResolveWorkspaceFullPath(canonical);
        if (File.Exists(full))
        {
            var fi = new FileInfo(full);
            if (fi.Length > MaxReadBytes)
            {
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Asset '{canonical}' ({fi.Length} bytes) exceeds maximum readable size of {MaxReadBytes} bytes.");
            }

            data = File.ReadAllBytes(full);
            source = "workspace";
            return true;
        }

        if (_stockArchive is not null && TryReadFromStockArchive(canonical, out byte[] stockData))
        {
            if (stockData.Length > MaxReadBytes)
            {
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"Stock asset '{canonical}' ({stockData.Length} bytes) exceeds maximum readable size of {MaxReadBytes} bytes.");
            }

            data = stockData;
            source = "stock";
            return true;
        }

        if (TryResolveLooseFmodPath(canonical, out string fmodFile))
        {
            var fi = new FileInfo(fmodFile);
            if (fi.Length > MaxReadBytes)
            {
                throw new EditorException(
                    EditorErrorCodes.InvalidArgument,
                    $"FMOD asset '{canonical}' ({fi.Length} bytes) exceeds maximum readable size of {MaxReadBytes} bytes.");
            }

            data = File.ReadAllBytes(fmodFile);
            source = "stock";
            return true;
        }

        data = [];
        source = "none";
        return false;
    }

    public byte[] ReadBytes(string virtualPath, out string source)
    {
        if (!TryReadBytes(virtualPath, out byte[] data, out source))
        {
            throw new EditorException(EditorErrorCodes.NotFound, $"Asset not found: '{virtualPath}'.");
        }

        return data;
    }

    public bool TryReadStockBytes(string virtualPath, out byte[] data)
    {
        string canonical = NormalizeVirtualPath(virtualPath);
        if (_stockArchive is not null && TryReadFromStockArchive(canonical, out byte[] stockData))
        {
            data = stockData;
            return true;
        }

        if (TryResolveLooseFmodPath(canonical, out string fmodFile))
        {
            var fi = new FileInfo(fmodFile);
            if (fi.Length <= MaxReadBytes)
            {
                data = File.ReadAllBytes(fmodFile);
                return true;
            }
        }

        data = [];
        return false;
    }

    private bool TryGetFmodDirectory(out string fmodDir)
    {
        if (!string.IsNullOrWhiteSpace(BundlesRoot))
        {
            string candidate = Path.Combine(BundlesRoot, "FMOD");
            if (Directory.Exists(candidate))
            {
                fmodDir = Path.GetFullPath(candidate);
                return true;
            }
        }

        fmodDir = string.Empty;
        return false;
    }

    private bool TryResolveLooseFmodPath(string canonicalVirtualPath, out string fullPath)
    {
        if (canonicalVirtualPath.StartsWith("fmod/", StringComparison.OrdinalIgnoreCase)
            && TryGetFmodDirectory(out string fmodDir))
        {
            string rel = canonicalVirtualPath[5..].Replace('/', Path.DirectorySeparatorChar);
            string candidate = Path.GetFullPath(Path.Combine(fmodDir, rel));
            string prefix = fmodDir.EndsWith(Path.DirectorySeparatorChar)
                ? fmodDir
                : fmodDir + Path.DirectorySeparatorChar;
            if (candidate.StartsWith(prefix, PathComparison) && File.Exists(candidate))
            {
                fullPath = candidate;
                return true;
            }
        }

        fullPath = string.Empty;
        return false;
    }

    /// <summary>
    /// Accepts either a PoE client root directory containing <c>Bundles2/_.index.bin</c>
    /// or a direct <c>Bundles2</c> directory containing <c>_.index.bin</c>.
    /// </summary>
    public static string ResolveBundlesRoot(string bundlesRoot)
    {
        string full = Path.GetFullPath(bundlesRoot);
        if (Directory.Exists(full)
            && !File.Exists(Path.Combine(full, "Bundles2", "_.index.bin"))
            && File.Exists(Path.Combine(full, "_.index.bin")))
        {
            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)
                && File.Exists(Path.Combine(parent, "Bundles2", "_.index.bin")))
            {
                return parent;
            }
        }

        return full;
    }

    private bool TryReadFromStockArchive(string canonical, out byte[] data)
    {
        try
        {
            return _stockArchive!.TryReadFile(canonical, out data);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidOperationException)
        {
            throw WrapStockArchiveException(ex, canonical);
        }
    }

    private EditorException WrapStockArchiveException(Exception ex, string context)
    {
        bool looksLikeOozFailure =
            ex is EndOfStreamException
            || ex.Message.Contains("pipe has been ended", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("ooz_worker", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("Selkie/Leviathan", StringComparison.OrdinalIgnoreCase);

        if (!looksLikeOozFailure)
        {
            return new EditorException(
                EditorErrorCodes.InternalError,
                $"Failed to read stock archive for '{context}': {ex.Message}");
        }

        string? oozWorker = FindOozWorkerScript();
        if (!string.IsNullOrEmpty(oozWorker))
        {
            string oozDir = Path.GetDirectoryName(oozWorker) ?? string.Empty;
            string oozWasmPkg = Path.Combine(oozDir, "node_modules", "ooz-wasm");
            if (!Directory.Exists(oozWasmPkg))
            {
                return new EditorException(
                    EditorErrorCodes.InternalError,
                    $"ERR_MODULE_NOT_FOUND: Cannot find package 'ooz-wasm' imported from '{oozWorker}' while reading '{context}'. " +
                    $"Run 'npm ci' in '{oozDir}' or set LOCALEXILE_OOZ_WORKER to a checkout with node_modules installed. (Original error: {ex.Message})");
            }
        }

        return new EditorException(
            EditorErrorCodes.InternalError,
            $"Bundles2 Oodle decompression failed for '{context}': {ex.Message}. " +
            "Ensure Node.js and 'node_modules/ooz-wasm' are installed in Tools/ooz (run 'npm ci'), or set LOCALEXILE_OOZ_WORKER.");
    }

    private string? FindOozWorkerScript()
    {
        string? envWorker = Environment.GetEnvironmentVariable("LOCALEXILE_OOZ_WORKER");
        if (!string.IsNullOrWhiteSpace(envWorker) && File.Exists(envWorker))
        {
            return Path.GetFullPath(envWorker);
        }

        string?[] startDirs = [BundlesRoot, AppContext.BaseDirectory, WorkspaceRoot];
        foreach (string? start in startDirs)
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

            string? dir = Path.GetFullPath(start);
            for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(dir); depth++)
            {
                string candidate = Path.Combine(dir, "Tools", "ooz", "ooz_worker.mjs");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                string serverCandidate = Path.Combine(dir, "server", "Tools", "ooz", "ooz_worker.mjs");
                if (File.Exists(serverCandidate))
                {
                    return serverCandidate;
                }

                dir = Path.GetDirectoryName(dir);
            }
        }

        return null;
    }

    public void EnsureWritesAllowed()
    {
        if (!AllowWrites)
        {
            throw new EditorException(
                EditorErrorCodes.ReadOnlyMode,
                "Workspace is open in read-only mode. Pass --allow-writes to enable mutations.");
        }
    }

    /// <summary>Atomically writes <paramref name="bytes"/> into the workspace overlay with a <c>.bak</c> backup.</summary>
    public void WriteAtomic(string virtualPath, byte[] bytes)
    {
        EnsureWritesAllowed();
        string canonical = NormalizeVirtualPath(virtualPath);
        string full = ResolveWorkspaceFullPath(canonical);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tmpPath = $"{full}.tmp.{Guid.NewGuid():N}";
        string bakPath = $"{full}.bak";
        try
        {
            WriteAndFlushFile(tmpPath, bytes);
            if (File.Exists(full))
            {
                EnsureSafeBackupPath(bakPath);
                File.Copy(full, bakPath, overwrite: true);
            }

            File.Move(tmpPath, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try { File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
            }
        }
    }

    internal static void WriteAndFlushFile(string path, ReadOnlySpan<byte> bytes)
    {
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 65536);
        fs.Write(bytes);
        fs.Flush(flushToDisk: true);
    }

    public void DeleteAtomic(string virtualPath)
    {
        EnsureWritesAllowed();
        string canonical = NormalizeVirtualPath(virtualPath);
        string full = ResolveWorkspaceFullPath(canonical);
        if (File.Exists(full))
        {
            string bakPath = $"{full}.bak";
            EnsureSafeBackupPath(bakPath);
            File.Copy(full, bakPath, overwrite: true);
            File.Delete(full);
        }
    }

    private static void EnsureSafeBackupPath(string bakPath)
    {
        var bakInfo = new FileInfo(bakPath);
        if (bakInfo.LinkTarget is not null
            || (bakInfo.Exists && bakInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            || Directory.Exists(bakPath))
        {
            throw new EditorException(
                EditorErrorCodes.PathOutsideWorkspace,
                $"Refusing to write backup through symlink/reparse point: '{Path.GetFileName(bakPath)}'.");
        }
    }

    public IReadOnlyList<WorkspaceFileEntry> ListFiles(
        string? prefix = null,
        string? extension = null,
        int limit = 200,
        bool includeStock = true)
    {
        string normPrefix = string.IsNullOrWhiteSpace(prefix)
            ? string.Empty
            : prefix.Replace('\\', '/').TrimStart('/');
        string? normExt = string.IsNullOrWhiteSpace(extension)
            ? null
            : (extension.StartsWith('.') ? extension : "." + extension);

        int max = Math.Clamp(limit, 1, 50000);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<WorkspaceFileEntry>();

        if (Directory.Exists(WorkspaceRoot))
        {
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
            };

            foreach (string file in Directory.EnumerateFiles(WorkspaceRoot, "*", enumOptions))
            {
                string rel = Path.GetRelativePath(WorkspaceRoot, file).Replace('\\', '/');
                if (IsInternalMetadataPath(rel))
                {
                    continue;
                }

                if (!MatchesFilter(rel, normPrefix, normExt))
                {
                    continue;
                }

                if (seen.Add(rel))
                {
                    var fi = new FileInfo(file);
                    results.Add(new WorkspaceFileEntry(rel, "workspace", fi.Length, Path.GetExtension(rel)));
                    if (results.Count >= max)
                    {
                        return results;
                    }
                }
            }
        }

        if (includeStock && _stockArchive is not null)
        {
            foreach (string stockPath in _stockArchive.ListPaths(string.IsNullOrEmpty(normPrefix) ? null : normPrefix))
            {
                if (!MatchesFilter(stockPath, normPrefix, normExt))
                {
                    continue;
                }

                if (seen.Add(stockPath))
                {
                    results.Add(new WorkspaceFileEntry(stockPath, "stock", -1, Path.GetExtension(stockPath)));
                    if (results.Count >= max)
                    {
                        return results;
                    }
                }
            }
        }

        return results;
    }

    public IReadOnlyList<WorkspaceFileEntry> ListFilesByExtensions(
        IReadOnlySet<string> extensions,
        int limit = 200,
        bool includeStock = true,
        string? pathContains = null)
    {
        if (extensions.Count == 0)
        {
            return [];
        }

        string? filter = string.IsNullOrWhiteSpace(pathContains) ? null : pathContains.Trim();
        int max = limit <= 0 ? int.MaxValue : limit;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<WorkspaceFileEntry>();

        if (Directory.Exists(WorkspaceRoot))
        {
            var enumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
            };

            foreach (string file in Directory.EnumerateFiles(WorkspaceRoot, "*", enumOptions))
            {
                string rel = Path.GetRelativePath(WorkspaceRoot, file).Replace('\\', '/');
                if (IsInternalMetadataPath(rel))
                {
                    continue;
                }

                string ext = Path.GetExtension(rel);
                if (!extensions.Contains(ext))
                {
                    continue;
                }

                if (filter is not null && !rel.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(rel))
                {
                    var fi = new FileInfo(file);
                    results.Add(new WorkspaceFileEntry(rel, "workspace", fi.Length, ext));
                    if (results.Count >= max)
                    {
                        return results;
                    }
                }
            }
        }

        if (includeStock && _stockArchive is not null)
        {
            if (max == int.MaxValue || extensions.Count <= 1)
            {
                foreach (string stockPath in _stockArchive.ListPaths(null))
                {
                    string ext = Path.GetExtension(stockPath);
                    if (!extensions.Contains(ext))
                    {
                        continue;
                    }

                    if (filter is not null && !stockPath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (seen.Add(stockPath))
                    {
                        results.Add(new WorkspaceFileEntry(stockPath, "stock", -1, ext));
                        if (results.Count >= max)
                        {
                            return results;
                        }
                    }
                }
            }
            else
            {
                // Round-robin across extensions so large buckets (e.g. 50k .mat/.tgt) never starve rarer formats (.ui/.ot/.it/.ao/.env/.geal).
                var buckets = new Dictionary<string, Queue<WorkspaceFileEntry>>(StringComparer.OrdinalIgnoreCase);
                foreach (string stockPath in _stockArchive.ListPaths(null))
                {
                    string ext = Path.GetExtension(stockPath);
                    if (!extensions.Contains(ext))
                    {
                        continue;
                    }

                    if (filter is not null && !stockPath.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (seen.Add(stockPath))
                    {
                        if (!buckets.TryGetValue(ext, out Queue<WorkspaceFileEntry>? q))
                        {
                            q = new Queue<WorkspaceFileEntry>();
                            buckets[ext] = q;
                        }

                        q.Enqueue(new WorkspaceFileEntry(stockPath, "stock", -1, ext));
                    }
                }

                var queues = buckets.Values.ToList();
                bool added;
                do
                {
                    added = false;
                    foreach (Queue<WorkspaceFileEntry> q in queues)
                    {
                        if (q.Count == 0)
                        {
                            continue;
                        }

                        results.Add(q.Dequeue());
                        added = true;
                        if (results.Count >= max)
                        {
                            return results;
                        }
                    }
                }
                while (added);
            }
        }

        if (includeStock && results.Count < max && TryGetFmodDirectory(out string fmodDir)
            && (extensions.Contains(".bank") || extensions.Contains(".bnk") || extensions.Contains(".wem")))
        {
            var fmodEnumOptions = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
            };

            foreach (string file in Directory.EnumerateFiles(fmodDir, "*", fmodEnumOptions))
            {
                string ext = Path.GetExtension(file);
                if (!extensions.Contains(ext))
                {
                    continue;
                }

                string rel = "fmod/" + Path.GetRelativePath(fmodDir, file).Replace('\\', '/');
                if (filter is not null && !rel.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(rel))
                {
                    var fi = new FileInfo(file);
                    results.Add(new WorkspaceFileEntry(rel, "stock", fi.Length, ext));
                    if (results.Count >= max)
                    {
                        return results;
                    }
                }
            }
        }

        return results;
    }

    public IReadOnlyList<WorkspaceSearchHit> Search(
        string query,
        string? prefix = null,
        string? extension = null,
        int limit = 100,
        bool searchContent = false)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw new EditorException(EditorErrorCodes.InvalidArgument, "Search query must not be empty.");
        }

        int max = Math.Clamp(limit, 1, 1000);
        var hits = new List<WorkspaceSearchHit>();
        IReadOnlyList<WorkspaceFileEntry> files = ListFiles(prefix, extension, limit: 2000, includeStock: !searchContent);

        foreach (WorkspaceFileEntry entry in files)
        {
            if (hits.Count >= max)
            {
                break;
            }

            if (entry.VirtualPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(new WorkspaceSearchHit(entry.VirtualPath, entry.Source, "path"));
                continue;
            }

            if (searchContent && entry.Source == "workspace" && entry.SizeBytes is >= 0 and <= 2 * 1024 * 1024)
            {
                if (!TryReadBytes(entry.VirtualPath, out byte[] raw, out _))
                {
                    continue;
                }

                string text = AssetTextEncoding.NormalizeToLf(AssetTextEncoding.Decode(raw));
                string[] lines = text.Split('\n');
                for (int i = 0; i < lines.Length && hits.Count < max; i++)
                {
                    if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        string snippet = lines[i].Trim();
                        if (snippet.Length > 160)
                        {
                            snippet = snippet[..160] + "...";
                        }

                        hits.Add(new WorkspaceSearchHit(entry.VirtualPath, entry.Source, "content", i + 1, snippet));
                        break;
                    }
                }
            }
        }

        return hits;
    }

    private static bool IsInternalMetadataPath(string relPath)
    {
        if (string.IsNullOrEmpty(relPath) || relPath == ".")
        {
            return false;
        }

        foreach (string seg in relPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || seg.Equals(".le-editor", StringComparison.OrdinalIgnoreCase)
                || seg.Equals(HistoryDirectoryName, StringComparison.OrdinalIgnoreCase)
                || seg.Equals(SnapshotsDirectoryName, StringComparison.OrdinalIgnoreCase)
                || seg.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
                || seg.Contains(".le-tmp.", StringComparison.OrdinalIgnoreCase)
                || seg.Contains(".tmp.", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesFilter(string relPath, string prefix, string? ext)
    {
        if (!string.IsNullOrEmpty(prefix) && !relPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (ext is not null && !relPath.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public void Dispose()
    {
        _stockArchive?.Dispose();
    }
}
