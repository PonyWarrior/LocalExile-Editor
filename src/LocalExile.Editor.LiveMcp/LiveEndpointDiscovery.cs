using System.Globalization;
using System.Text.RegularExpressions;
using LocalExile.Editor.Core.Diagnostics;

namespace LocalExile.Editor.LiveMcp;

public static class LiveErrorCodes
{
    public const string NonLoopbackUrl = "ERR_NON_LOOPBACK_URL";
    public const string LiveDisconnected = "ERR_LIVE_DISCONNECTED";
    public const string LiveUnauthorized = "ERR_LIVE_UNAUTHORIZED";
    public const string LiveNotConfigured = "ERR_LIVE_NOT_CONFIGURED";
    public const string LiveRemoteError = "ERR_LIVE_REMOTE_ERROR";
}

public sealed record LiveEndpointConfig(Uri BaseUri, string BearerToken, string? TokenFilePath = null);

public sealed record LiveMcpOptions(
    string? ClientUrl = null,
    string? ClientTokenFile = null,
    string? ClientToken = null,
    string? ServerUrl = null,
    string? ServerTokenFile = null,
    string? ServerToken = null,
    string? SearchDirectory = null,
    bool AllowWrites = false);

/// <summary>
/// Loopback-only URL validation and bearer token file auto-discovery for LECE (<c>lece-ctl-&lt;port&gt;.token</c>)
/// and GameServer.Gateway (<c>.le-gateway-rpc-&lt;port&gt;.token</c>).
/// </summary>
public static partial class LiveEndpointDiscovery
{
    [GeneratedRegex(@"^lece-ctl-(\d+)\.token$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClientTokenFileRegex();

    [GeneratedRegex(@"^\.le-gateway-rpc-(\d+)\.token$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerTokenFileRegex();

    /// <summary>
    /// Validates that <paramref name="rawUrl"/> is an <c>http</c> or <c>https</c> loopback URL
    /// (<c>127.0.0.1</c>, <c>localhost</c>, or <c>[::1]</c>) with no embedded credentials.
    /// </summary>
    public static Uri ValidateLoopbackUrl(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            throw new EditorException(LiveErrorCodes.NonLoopbackUrl, "URL must not be empty.");
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            throw new EditorException(LiveErrorCodes.NonLoopbackUrl, $"Invalid URL: '{rawUrl}'.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new EditorException(
                LiveErrorCodes.NonLoopbackUrl,
                $"Only http/https loopback URLs are permitted (got scheme '{uri.Scheme}').");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new EditorException(LiveErrorCodes.NonLoopbackUrl, "URLs with embedded credentials are forbidden.");
        }

        if (!IsLoopbackHost(uri.Host))
        {
            throw new EditorException(
                LiveErrorCodes.NonLoopbackUrl,
                $"Non-loopback host '{uri.Host}' is forbidden. Only 127.0.0.1, localhost, and [::1] are allowed.");
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority));
    }

    public static bool IsLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string trimmed = host.Trim();
        return string.Equals(trimmed, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "[::1]", StringComparison.Ordinal)
            || string.Equals(trimmed, "::1", StringComparison.Ordinal);
    }

    public static LiveEndpointConfig? ResolveClientEndpoint(LiveMcpOptions options)
        => ResolveEndpoint(
            explicitUrl: options.ClientUrl,
            explicitTokenFile: options.ClientTokenFile,
            explicitToken: options.ClientToken ?? Environment.GetEnvironmentVariable("LECE_CTL_TOKEN"),
            searchDirs: BuildSearchDirectories(options.SearchDirectory, Environment.GetEnvironmentVariable("LECE_CTL_TOKEN_DIR")),
            filePattern: "lece-ctl-*.token",
            portRegex: ClientTokenFileRegex());

    public static LiveEndpointConfig? ResolveServerEndpoint(LiveMcpOptions options)
        => ResolveEndpoint(
            explicitUrl: options.ServerUrl,
            explicitTokenFile: options.ServerTokenFile,
            explicitToken: options.ServerToken
                ?? Environment.GetEnvironmentVariable("LE_EDITOR_RPC_TOKEN")
                ?? Environment.GetEnvironmentVariable("LOCALEXILE_LIVE_EDITOR_RPC_TOKEN"),
            searchDirs: BuildSearchDirectories(options.SearchDirectory, Environment.GetEnvironmentVariable("LE_EDITOR_RPC_TOKEN_DIR")),
            filePattern: ".le-gateway-rpc-*.token",
            portRegex: ServerTokenFileRegex());

    private static LiveEndpointConfig? ResolveEndpoint(
        string? explicitUrl,
        string? explicitTokenFile,
        string? explicitToken,
        IReadOnlyList<string> searchDirs,
        string filePattern,
        Regex portRegex)
    {
        Uri? validatedUri = !string.IsNullOrWhiteSpace(explicitUrl)
            ? ValidateLoopbackUrl(explicitUrl)
            : null;

        string? tokenFile;
        if (!string.IsNullOrWhiteSpace(explicitTokenFile))
        {
            tokenFile = Path.GetFullPath(explicitTokenFile);
        }
        else if (validatedUri is not null)
        {
            // Never attach an unrelated port's bearer token when an explicit URL is specified.
            tokenFile = FindMatchingPortTokenFile(searchDirs, filePattern, portRegex, validatedUri.Port);
        }
        else
        {
            tokenFile = FindNewestTokenFile(searchDirs, filePattern);
        }

        string? token = !string.IsNullOrWhiteSpace(explicitToken) ? explicitToken.Trim() : null;
        if (token is null && tokenFile is not null && File.Exists(tokenFile))
        {
            string raw = File.ReadAllText(tokenFile).Trim();
            if (!string.IsNullOrEmpty(raw))
            {
                token = raw;
            }
        }

        if (validatedUri is null && tokenFile is not null)
        {
            Match m = portRegex.Match(Path.GetFileName(tokenFile));
            if (m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) && port is > 0 and <= 65535)
            {
                validatedUri = ValidateLoopbackUrl($"http://127.0.0.1:{port}");
            }
        }

        if (validatedUri is null)
        {
            return null;
        }

        return new LiveEndpointConfig(validatedUri, token ?? string.Empty, tokenFile);
    }

    private static List<string> BuildSearchDirectories(string? searchDir, string? envDir)
    {
        var dirs = new List<string>();
        void AddIfExists(string? dir)
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string full = Path.GetFullPath(dir);
                if (Directory.Exists(full) && !dirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    dirs.Add(full);
                }
            }
        }

        AddIfExists(searchDir);
        if (!string.IsNullOrWhiteSpace(searchDir))
        {
            AddIfExists(Path.Combine(searchDir, "data"));
        }

        AddIfExists(envDir);
        string cwd = Directory.GetCurrentDirectory();
        AddIfExists(cwd);
        AddIfExists(Path.Combine(cwd, "data"));
        return dirs;
    }

    private static string? FindMatchingPortTokenFile(IReadOnlyList<string> searchDirs, string pattern, Regex portRegex, int requiredPort)
    {
        string? bestPath = null;
        DateTime bestWriteUtc = DateTime.MinValue;

        foreach (string dir in searchDirs)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    Match m = portRegex.Match(Path.GetFileName(file));
                    if (!m.Success
                        || !int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port)
                        || port != requiredPort)
                    {
                        continue;
                    }

                    DateTime writeUtc = File.GetLastWriteTimeUtc(file);
                    if (bestPath is null || writeUtc > bestWriteUtc)
                    {
                        bestPath = file;
                        bestWriteUtc = writeUtc;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible directories during best-effort discovery.
            }
        }

        return bestPath;
    }

    private static string? FindNewestTokenFile(IReadOnlyList<string> searchDirs, string pattern)
    {
        string? bestPath = null;
        DateTime bestWriteUtc = DateTime.MinValue;

        foreach (string dir in searchDirs)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    DateTime writeUtc = File.GetLastWriteTimeUtc(file);
                    if (bestPath is null || writeUtc > bestWriteUtc)
                    {
                        bestPath = file;
                        bestWriteUtc = writeUtc;
                    }
                }
            }
            catch
            {
                // Ignore inaccessible directories during best-effort discovery.
            }
        }

        return bestPath;
    }
}
