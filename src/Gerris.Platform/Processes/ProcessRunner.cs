using Gerris.Core.Results;

namespace Gerris.Platform.Processes;

/// <summary>How an owned process ended. <see cref="Cancelled"/> means Gerris terminated its tree on request.</summary>
public sealed record ProcessExit(int ExitCode, bool Cancelled);

/// <summary>Runs an owned process to completion with output capture and tree-wide cancellation.</summary>
public static class ProcessRunner
{
    /// <summary>
    /// Starts <paramref name="spec"/>, streams its output to <paramref name="sink"/> and returns when the process has
    /// exited and both output streams are closed. Cancelling <paramref name="cancellationToken"/> terminates the
    /// process and all of its descendants (they may hold the output pipes open) and reports <c>Cancelled</c>.
    /// </summary>
    public static async Task<OperationResult<ProcessExit>> RunAsync(
        ProcessSpec spec,
        Action<OutputChunk> sink,
        Action<StreamWriter>? writeInput = null,
        CancellationToken cancellationToken = default)
    {
        var started = ProcessLauncher.Start(spec);
        if (!started.IsSuccess)
        {
            return OperationResult<ProcessExit>.Failure(started.Error);
        }

        using var process = started.Value;
        var capture = process.CaptureOutputAsync(sink, CancellationToken.None);
        writeInput?.Invoke(process.StandardInput);
        process.StandardInput.Close();

        var cancelled = false;
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
            await process.TerminateTreeAsync(CancellationToken.None).ConfigureAwait(false);
        }

        await capture.ConfigureAwait(false);
        return OperationResult.Success(new ProcessExit(process.ExitCode, cancelled));
    }
}
