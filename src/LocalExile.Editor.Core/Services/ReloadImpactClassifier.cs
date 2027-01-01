namespace LocalExile.Editor.Core.Services;

public enum ReloadImpactKind
{
    HotReloadable,
    RequiresClientRestart,
    RequiresServerRestart,
    RequiresClientAndServerRestart,
}

public sealed record ReloadImpactClassification(
    ReloadImpactKind Kind,
    string BadgeText,
    string Reason)
{
    public bool IsHotReloadable => Kind == ReloadImpactKind.HotReloadable;
    public bool RequiresClientRestart => Kind is ReloadImpactKind.RequiresClientRestart or ReloadImpactKind.RequiresClientAndServerRestart;
    public bool RequiresServerRestart => Kind is ReloadImpactKind.RequiresServerRestart or ReloadImpactKind.RequiresClientAndServerRestart;
}

public sealed record WorkspaceReloadImpactSummary(
    int TotalFiles,
    int HotReloadableCount,
    int ClientRestartCount,
    int ServerRestartCount,
    IReadOnlyList<string> HotReloadableFiles,
    IReadOnlyList<string> ClientRestartFiles,
    IReadOnlyList<string> ServerRestartFiles)
{
    public bool RequiresClientRestart => ClientRestartCount > 0;
    public bool RequiresServerRestart => ServerRestartCount > 0;
    public bool HasAnyChanges => TotalFiles > 0;

    public string SummaryBadgeText
    {
        get
        {
            if (TotalFiles == 0)
            {
                return "Clean";
            }

            if (RequiresClientRestart && RequiresServerRestart)
            {
                return "Client + Server Restart";
            }

            if (RequiresServerRestart)
            {
                return "Server Restart Needed";
            }

            if (RequiresClientRestart)
            {
                return "Client Restart Needed";
            }

            return "Hot-Reload Ready";
        }
    }

    public string SummaryDetailText
    {
        get
        {
            if (TotalFiles == 0)
            {
                return "No modified workspace files.";
            }

            var parts = new List<string>(3);
            if (HotReloadableCount > 0)
            {
                parts.Add($"{HotReloadableCount} hot-reloadable");
            }

            if (ClientRestartCount > 0)
            {
                parts.Add($"{ClientRestartCount} client restart");
            }

            if (ServerRestartCount > 0)
            {
                parts.Add($"{ServerRestartCount} server restart");
            }

            return string.Join(" · ", parts);
        }
    }
}

/// <summary>
/// Classifies modified workspace files into Hot-Reloadable (textures, shaders, text/art overlays),
/// Requires Client Restart (.psg, .datc64, startup-cached files), or Requires Server Restart (data/client.db).
/// </summary>
public static class ReloadImpactClassifier
{
    public static ReloadImpactClassification Classify(string? virtualPath)
    {
        string norm = (virtualPath ?? string.Empty).Trim().Replace('\\', '/').TrimStart('/');
        string fileName = Path.GetFileName(norm);
        string ext = Path.GetExtension(norm);

        // Server DB changes (data/client.db or non-world.db SQLite databases) require a Server restart.
        if (string.Equals(norm, "data/client.db", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "client.db", StringComparison.OrdinalIgnoreCase)
            || ((string.Equals(ext, ".db", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(ext, ".sqlite", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(ext, ".sqlite3", StringComparison.OrdinalIgnoreCase))
                && !string.Equals(fileName, "world.db", StringComparison.OrdinalIgnoreCase)))
        {
            return new ReloadImpactClassification(
                ReloadImpactKind.RequiresServerRestart,
                "Server Restart",
                "Server database change (client.db) requires restarting the LocalExile server.");
        }

        // Passive/Atlas graphs (.psg) and data tables (.datc64/.datcl64) are read by both PoE client and LocalExile server.
        if (string.Equals(ext, ".psg", StringComparison.OrdinalIgnoreCase))
        {
            return new ReloadImpactClassification(
                ReloadImpactKind.RequiresClientAndServerRestart,
                "Client + Server Restart",
                "Passive/Atlas tree (.psg) affects both server graph DB and client cache; restart server and client.");
        }

        if (string.Equals(ext, ".datc64", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".datcl64", StringComparison.OrdinalIgnoreCase))
        {
            return new ReloadImpactClassification(
                ReloadImpactKind.RequiresClientAndServerRestart,
                "Client + Server Restart",
                "Data table (.datc64) affects both server DB and client cache; restart server and client.");
        }

        if (string.Equals(norm, "art/uiimages1.txt", StringComparison.OrdinalIgnoreCase))
        {
            return new ReloadImpactClassification(
                ReloadImpactKind.RequiresClientRestart,
                "Client Restart",
                "UI image atlas index is startup-cached by PoE; client restart required.");
        }

        if (string.Equals(ext, ".ffx", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ext, ".inc", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(ext, ".hlsl", StringComparison.OrdinalIgnoreCase)
                && norm.StartsWith("shaders/include/", StringComparison.OrdinalIgnoreCase)))
        {
            return new ReloadImpactClassification(
                ReloadImpactKind.RequiresClientRestart,
                "Client Restart",
                "Global shader include changes require a client restart.");
        }

        return new ReloadImpactClassification(
            ReloadImpactKind.HotReloadable,
            "Hot-Reload",
            "Can be hot-reloaded live without restarting the client or server.");
    }

    public static WorkspaceReloadImpactSummary Summarize(IEnumerable<string> modifiedVirtualPaths)
    {
        ArgumentNullException.ThrowIfNull(modifiedVirtualPaths);

        var hot = new List<string>();
        var client = new List<string>();
        var server = new List<string>();

        foreach (string rawPath in modifiedVirtualPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                continue;
            }

            ReloadImpactClassification cls = Classify(rawPath);
            switch (cls.Kind)
            {
                case ReloadImpactKind.RequiresClientAndServerRestart:
                    client.Add(rawPath);
                    server.Add(rawPath);
                    break;
                case ReloadImpactKind.RequiresServerRestart:
                    server.Add(rawPath);
                    break;
                case ReloadImpactKind.RequiresClientRestart:
                    client.Add(rawPath);
                    break;
                default:
                    hot.Add(rawPath);
                    break;
            }
        }

        int totalUnique = hot.Count + new HashSet<string>(client.Concat(server), StringComparer.OrdinalIgnoreCase).Count;
        return new WorkspaceReloadImpactSummary(
            TotalFiles: totalUnique,
            HotReloadableCount: hot.Count,
            ClientRestartCount: client.Count,
            ServerRestartCount: server.Count,
            HotReloadableFiles: hot,
            ClientRestartFiles: client,
            ServerRestartFiles: server);
    }
}
