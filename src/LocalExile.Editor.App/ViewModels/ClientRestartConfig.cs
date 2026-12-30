using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LocalExile.Editor.App.ViewModels;

/// <summary>
/// Launch and PID-tracking configuration for safely restarting the isolated sandboxed PoE client
/// in Live mode without ever touching any unrelated user client process.
/// </summary>
public sealed record ClientRestartConfig(
    string ClientExePath,
    string? WorkingDirectory = null,
    string? Arguments = null,
    string? PidFilePath = null,
    int? LecePort = null,
    string? LeceOverlayDir = null)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientExePath);
}

public interface IClientProcessRunner
{
    bool FileExists(string path);
    string? TryGetProcessExecutablePath(int pid);
    bool TryStopProcess(int pid, int gracefulTimeoutMs = 3000, int killTimeoutMs = 5000);
    int StartProcess(
        string exePath,
        string? workingDirectory,
        string? arguments,
        IReadOnlyDictionary<string, string> environmentVariables);
}

public sealed class OsClientProcessRunner : IClientProcessRunner
{
    public static OsClientProcessRunner Instance { get; } = new();

    public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    public string? TryGetProcessExecutablePath(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        try
        {
            using Process proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                return null;
            }

            return proc.MainModule?.FileName;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    public bool TryStopProcess(int pid, int gracefulTimeoutMs = 3000, int killTimeoutMs = 5000)
    {
        if (pid <= 0)
        {
            return true;
        }

        try
        {
            using Process proc = Process.GetProcessById(pid);
            if (proc.HasExited)
            {
                return true;
            }

            try
            {
                proc.CloseMainWindow();
            }
            catch
            {
                // Ignore if process has no main window.
            }

            if (!proc.WaitForExit(gracefulTimeoutMs))
            {
                try
                {
                    proc.Kill(entireProcessTree: false);
                }
                catch
                {
                    // Process may have exited concurrently.
                }

                proc.WaitForExit(killTimeoutMs);
            }

            return proc.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    public int StartProcess(
        string exePath,
        string? workingDirectory,
        string? arguments,
        IReadOnlyDictionary<string, string> environmentVariables)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.GetDirectoryName(exePath) ?? string.Empty
                : workingDirectory,
            Arguments = arguments ?? string.Empty,
            UseShellExecute = false,
        };

        foreach (KeyValuePair<string, string> kv in environmentVariables)
        {
            psi.Environment[kv.Key] = kv.Value;
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            throw new InvalidOperationException($"Process.Start returned null for '{exePath}'.");
        }

        return proc.Id;
    }
}

public static class ClientRestartGuard
{
    public static bool IsExecutablePathMatch(string? runningProcessPath, string? expectedExePath)
    {
        if (string.IsNullOrWhiteSpace(runningProcessPath) || string.IsNullOrWhiteSpace(expectedExePath))
        {
            return false;
        }

        try
        {
            string normRunning = Path.GetFullPath(runningProcessPath.Trim());
            string normExpected = Path.GetFullPath(expectedExePath.Trim());
            return string.Equals(normRunning, normExpected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static int? TryReadPidFile(string? pidFilePath)
    {
        if (string.IsNullOrWhiteSpace(pidFilePath) || !File.Exists(pidFilePath))
        {
            return null;
        }

        try
        {
            string raw = File.ReadAllText(pidFilePath).Trim();
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid > 0)
            {
                return pid;
            }
        }
        catch
        {
            // Ignore unreadable PID file.
        }

        return null;
    }

    public static void WritePidFile(string? pidFilePath, int pid)
    {
        if (string.IsNullOrWhiteSpace(pidFilePath) || pid <= 0)
        {
            return;
        }

        string? dir = Path.GetDirectoryName(pidFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(pidFilePath, pid.ToString(CultureInfo.InvariantCulture), Encoding.ASCII);
    }
}
