using LocalExile.Client.AssetPipeline.Codecs;
using LocalExile.Client.AssetPipeline.Graphs;
using LocalExile.Client.AssetPipeline.UI;
using LocalExile.Editor.Core.Diagnostics;
using LocalExile.Editor.Core.Workspace;

namespace LocalExile.Editor.Core.Services;

public sealed record PreflightIssue(
    string VirtualPath,
    string Severity,
    string Message);

public sealed record PreflightReport(
    bool Ok,
    int FilesScanned,
    IReadOnlyList<PreflightIssue> Issues)
{
    public IReadOnlyList<PreflightIssue> Errors =>
        Issues.Where(static i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase)).ToList();

    public IReadOnlyList<string> BrokenVirtualPaths =>
        Errors
            .Select(static e => e.VirtualPath)
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>
/// Scans all workspace override files (excluding <c>.le-editor-history/</c>, <c>*.bak</c>, and <c>*.tmp.*</c>),
/// validates each file with its codec + <c>.psg</c> &lt;-&gt; <c>PassiveSkills.datc64</c> cross-check +
/// optional SQLite <c>PRAGMA quick_check</c>, so corrupt overrides are caught before launching the client or server.
/// </summary>
public sealed class WorkspacePreflightService
{
    private readonly EditorWorkspace _workspace;

    public WorkspacePreflightService(EditorWorkspace workspace)
    {
        _workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
    }

    public PreflightReport ValidateWorkspace(string? serverDbPath = null)
    {
        IReadOnlyList<WorkspaceFileEntry> overrides = _workspace.ListFiles(limit: 5000, includeStock: false);
        var issues = new List<PreflightIssue>();
        var scannedDbFullPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (WorkspaceFileEntry entry in overrides)
        {
            string ext = Path.GetExtension(entry.VirtualPath);
            if (ext.Equals(".db", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".sqlite", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".sqlite3", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    scannedDbFullPaths.Add(Path.GetFullPath(_workspace.ResolveWorkspaceFullPath(entry.VirtualPath)));
                }
                catch
                {
                    // Validation below reports any path resolution error.
                }
            }

            ValidateWorkspaceFile(entry.VirtualPath, issues);
        }

        if (!string.IsNullOrWhiteSpace(serverDbPath) && File.Exists(serverDbPath))
        {
            string resolvedServerDb = Path.GetFullPath(serverDbPath);
            if (!scannedDbFullPaths.Contains(resolvedServerDb)
                && !ServerPassiveSyncService.QuickCheckDatabase(serverDbPath, out string dbMsg))
            {
                issues.Add(new PreflightIssue(
                    Path.GetFileName(serverDbPath),
                    "error",
                    $"Server DB PRAGMA quick_check failed: {dbMsg}"));
            }
        }

        bool ok = !issues.Any(static i => string.Equals(i.Severity, "error", StringComparison.OrdinalIgnoreCase));
        return new PreflightReport(ok, overrides.Count, issues);
    }

    /// <summary>
    /// Safely snapshots and reverts/removes each broken workspace override file so the workspace returns to a clean state.
    /// </summary>
    public IReadOnlyList<string> RevertBrokenOverrides(
        IEnumerable<string> brokenVirtualPaths,
        RevisionHistoryService revisions)
    {
        ArgumentNullException.ThrowIfNull(brokenVirtualPaths);
        ArgumentNullException.ThrowIfNull(revisions);

        var reverted = new List<string>();
        foreach (string path in brokenVirtualPaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            try
            {
                if (!_workspace.WorkspaceFileExists(path))
                {
                    continue;
                }

                ResetToStockResult res = revisions.ResetToStockDefault(path, allowDeleteWorkspaceOnly: true);
                if (res.ResetPerformed)
                {
                    reverted.Add(res.VirtualPath);
                }
            }
            catch
            {
                // Skip non-workspace entries (e.g., external server DB path).
            }
        }

        return reverted;
    }

    private void ValidateWorkspaceFile(string virtualPath, List<PreflightIssue> issues)
    {
        string ext = Path.GetExtension(virtualPath).ToLowerInvariant();

        if (ext is ".db" or ".sqlite" or ".sqlite3")
        {
            try
            {
                string fullPath = _workspace.ResolveWorkspaceFullPath(virtualPath);
                if (!ServerPassiveSyncService.QuickCheckDatabase(fullPath, out string dbMsg))
                {
                    issues.Add(new PreflightIssue(virtualPath, "error", $"SQLite PRAGMA quick_check failed: {dbMsg}"));
                }
            }
            catch (Exception ex)
            {
                issues.Add(new PreflightIssue(virtualPath, "error", $"SQLite validation error: {ex.Message}"));
            }

            return;
        }

        byte[] bytes;
        try
        {
            string fullPath = _workspace.ResolveWorkspaceFullPath(virtualPath);
            bytes = File.ReadAllBytes(fullPath);
        }
        catch (Exception ex)
        {
            issues.Add(new PreflightIssue(virtualPath, "error", $"Failed to read override: {ex.Message}"));
            return;
        }

        if (ext == ".psg")
        {
            try
            {
                PassiveSkillGraphDocument doc = PassiveSkillGraphCodec.Instance.Parse(bytes, virtualPath);
                IReadOnlyList<EditorDiagnostic> psgDiags = PsgService.ValidateDocument(_workspace, doc, virtualPath);
                foreach (EditorDiagnostic d in psgDiags)
                {
                    if (string.Equals(d.Severity, "error", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(d.Severity, "warning", StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new PreflightIssue(virtualPath, d.Severity, d.Message));
                    }
                }
            }
            catch (Exception ex)
            {
                issues.Add(new PreflightIssue(virtualPath, "error", $"Failed to parse .psg: {ex.Message}"));
            }

            return;
        }

        if (ext == ".ui")
        {
            try
            {
                UiLayoutDocument uiDoc = UiLayoutCodec.Instance.Parse(bytes, virtualPath);
                foreach (AssetDiagnostic d in UiLayoutCodec.Instance.Validate(uiDoc, virtualPath))
                {
                    EditorDiagnostic ed = EditorDiagnostic.FromAssetDiagnostic(d, virtualPath);
                    if (string.Equals(ed.Severity, "error", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ed.Severity, "warning", StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(new PreflightIssue(virtualPath, ed.Severity, $"{ed.Code}: {ed.Message}"));
                    }
                }

                foreach (EditorDiagnostic d in UiService.ValidateNumericProperties(uiDoc, virtualPath))
                {
                    issues.Add(new PreflightIssue(virtualPath, d.Severity, $"{d.Code}: {d.Message}"));
                }
            }
            catch (Exception ex)
            {
                issues.Add(new PreflightIssue(virtualPath, "error", $"Failed to parse .ui: {ex.Message}"));
            }

            return;
        }

        IReadOnlyList<EditorDiagnostic> rtErrors = CodecRoundTripGate.Verify(virtualPath, bytes);
        foreach (EditorDiagnostic d in rtErrors)
        {
            issues.Add(new PreflightIssue(virtualPath, d.Severity, d.Message));
        }
    }
}
