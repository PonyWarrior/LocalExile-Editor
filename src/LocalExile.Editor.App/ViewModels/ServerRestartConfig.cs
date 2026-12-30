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

        var stdoutBuf = new StringBuilder();
        var stderrBuf = new StringBuilder();
        object bufLock = new();

        using Process proc = new() { StartInfo = psi };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (bufLock)
            {
                if (stdoutBuf.Length > 0)
                {
                    stdoutBuf.AppendLine();
                }

                stdoutBuf.Append(e.Data);
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                return;
            }

            lock (bufLock)
            {
                if (stderrBuf.Length > 0)
                {
                    stderrBuf.AppendLine();
                }

                stderrBuf.Append(e.Data);
            }
        };

        var exitedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        proc.EnableRaisingEvents = true;
        proc.Exited += (_, _) => exitedTcs.TrySetResult();

        if (!proc.Start())
        {
            throw new InvalidOperationException($"Process.Start returned false for '{psi.FileName}'.");
        }

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        if (proc.HasExited)
        {
            exitedTcs.TrySetResult();
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));

        try
        {
            // Await proc.Exited rather than WaitForExitAsync, which also waits for redirected stream EOF
            // and would stall until timeout when a detached child server inherits stdout/stderr handles.
            await exitedTcs.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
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
                // Ignore cleanup failure on timeout.
            }

            return new ServerRestartRunResult(-1, "Server restart script timed out after 45s.");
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

        // Stop async reads immediately so a long-lived child server inheriting pipe handles cannot hang exit.
        try
        {
            proc.CancelOutputRead();
            proc.CancelErrorRead();
        }
        catch
        {
            // Ignore if already closed.
        }

        string stdout;
        string stderr;
        lock (bufLock)
        {
            stdout = stdoutBuf.ToString().Trim();
            stderr = stderrBuf.ToString().Trim();
        }

        var combined = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            combined.Append(stdout);
        }

        if (!string.IsNullOrWhiteSpace(stderr))
        {
            if (combined.Length > 0)
            {
                combined.AppendLine();
            }

            combined.Append(stderr);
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
