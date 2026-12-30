using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace LocalExile.Editor.App.ViewModels;

/// <summary>
/// Configuration for safely restarting only the isolated LocalExile server instance in Live mode
/// without stealing focus or touching any unrelated server process.
/// </summary>
public sealed record ServerRestartConfig(
    string RestartScriptPath,
    string? WorkingDirectory = null,
    int? GatewayPort = null)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(RestartScriptPath);
}

public sealed record ServerRestartRunResult(int ExitCode, string Output);

public interface IServerRestartRunner
{
    bool FileExists(string path);
    Task<ServerRestartRunResult> RunRestartScriptAsync(
        string scriptPath,
        string? workingDirectory,
        CancellationToken ct = default);
    Task<bool> IsLoopbackPortListeningAsync(int port, CancellationToken ct = default);
}

public sealed class OsServerRestartRunner : IServerRestartRunner
{
    public static OsServerRestartRunner Instance { get; } = new();

    public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public async Task<ServerRestartRunResult> RunRestartScriptAsync(
        string scriptPath,
        string? workingDirectory,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(scriptPath))
        {
            throw new ArgumentException("Restart script path must not be empty.", nameof(scriptPath));
        }

        string ext = Path.GetExtension(scriptPath);
        string workdir = string.IsNullOrWhiteSpace(workingDirectory)
            ? Path.GetDirectoryName(scriptPath) ?? string.Empty
            : workingDirectory;

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workdir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        if (string.Equals(ext, ".ps1", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = "powershell.exe";
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
        }
        else
        {
            psi.FileName = scriptPath;
        }

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Process.Start returned null for '{psi.FileName}'.");

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);

        try
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignore cleanup failure on cancellation.
            }

            throw;
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        var combined = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            combined.Append(stdout.Trim());
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            if (combined.Length > 0)
            {
                combined.AppendLine();
            }

            combined.Append(stderr.Trim());
        }

        return new ServerRestartRunResult(proc.ExitCode, combined.ToString());
    }

    public async Task<bool> IsLoopbackPortListeningAsync(int port, CancellationToken ct = default)
    {
        if (port is <= 0 or > 65535)
        {
            return false;
        }

        try
        {
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(500));
            await client.ConnectAsync("127.0.0.1", port, timeoutCts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }
}
