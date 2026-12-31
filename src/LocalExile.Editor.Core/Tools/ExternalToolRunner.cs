using System.Diagnostics;

namespace LocalExile.Editor.Core.Tools;

public sealed record ExternalToolExecutionResult(
    bool Success,
    string ToolId,
    string? ExecutablePath,
    IReadOnlyList<string> Arguments,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    string? ErrorMessage = null);

public interface IExternalProcessExecutor
{
    Task<(int ExitCode, string StdOut, string StdErr)> ExecuteAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

internal sealed class DefaultExternalProcessExecutor : IExternalProcessExecutor
{
    public async Task<(int ExitCode, string StdOut, string StdErr)> ExecuteAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start external process '{executablePath}'.");

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best-effort */ }
            throw;
        }

        string stdout = await stdoutTask;
        string stderr = await stderrTask;
        return (proc.ExitCode, stdout, stderr);
    }
}

/// <summary>
/// Safe headless runner wiring all 4 <see cref="ExternalToolRegistry"/> CLI argument builders
/// (<c>blender</c>, <c>vgmstream-cli</c>, <c>ffmpeg</c>, <c>ffprobe</c>) with injectable process execution.
/// </summary>
public sealed class ExternalToolRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    private readonly ExternalToolRegistry _registry;
    private readonly IExternalProcessExecutor _executor;

    public ExternalToolRunner(ExternalToolRegistry registry, IExternalProcessExecutor? executor = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _executor = executor ?? new DefaultExternalProcessExecutor();
    }

    public Task<ExternalToolExecutionResult> RunBlenderGlbAsync(
        string glbPath,
        string? pythonScriptPath = null,
        bool background = true,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = ExternalToolRegistry.BuildBlenderGlbArgs(glbPath, pythonScriptPath, background);
        return RunToolAsync("blender", args, timeout, cancellationToken);
    }

    public Task<ExternalToolExecutionResult> RunVgmstreamDecodeAsync(
        string bankPath,
        string outputWavPath,
        int? subsongIndex = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = ExternalToolRegistry.BuildVgmstreamDecodeArgs(bankPath, outputWavPath, subsongIndex);
        return RunToolAsync("vgmstream-cli", args, timeout, cancellationToken);
    }

    public Task<ExternalToolExecutionResult> RunFfmpegTranscodeToOggAsync(
        string inputPath,
        string outputOggPath,
        int quality = 5,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = ExternalToolRegistry.BuildFfmpegTranscodeToOggArgs(inputPath, outputOggPath, quality);
        return RunToolAsync("ffmpeg", args, timeout, cancellationToken);
    }

    public Task<ExternalToolExecutionResult> RunFfprobeInspectAsync(
        string mediaPath,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> args = ExternalToolRegistry.BuildFfprobeInspectArgs(mediaPath);
        return RunToolAsync("ffprobe", args, timeout, cancellationToken);
    }

    private async Task<ExternalToolExecutionResult> RunToolAsync(
        string toolId,
        IReadOnlyList<string> args,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        ExternalToolStatus? status = _registry.Detect(toolId);
        if (status is null || !status.Available || string.IsNullOrWhiteSpace(status.ResolvedPath))
        {
            return new ExternalToolExecutionResult(
                Success: false,
                ToolId: toolId,
                ExecutablePath: null,
                Arguments: args,
                ExitCode: -1,
                StandardOutput: string.Empty,
                StandardError: string.Empty,
                ErrorMessage: $"External tool '{toolId}' was not found on PATH.");
        }

        try
        {
            (int exitCode, string stdout, string stderr) = await _executor.ExecuteAsync(
                status.ResolvedPath,
                args,
                timeout ?? DefaultTimeout,
                cancellationToken);

            return new ExternalToolExecutionResult(
                Success: exitCode == 0,
                ToolId: toolId,
                ExecutablePath: status.ResolvedPath,
                Arguments: args,
                ExitCode: exitCode,
                StandardOutput: stdout,
                StandardError: stderr,
                ErrorMessage: exitCode == 0 ? null : $"Tool '{toolId}' exited with code {exitCode}.");
        }
        catch (Exception ex)
        {
            return new ExternalToolExecutionResult(
                Success: false,
                ToolId: toolId,
                ExecutablePath: status.ResolvedPath,
                Arguments: args,
                ExitCode: -1,
                StandardOutput: string.Empty,
                StandardError: string.Empty,
                ErrorMessage: ex.Message);
        }
    }
}
