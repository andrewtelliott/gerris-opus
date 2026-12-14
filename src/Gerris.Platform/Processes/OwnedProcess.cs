using System.Diagnostics;

namespace Gerris.Platform.Processes;

public enum OutputStream
{
    Stdout,
    Stderr,
}

/// <summary>Decoded text read from one of the child's output streams.</summary>
public readonly record struct OutputChunk(OutputStream Stream, string Text);

/// <summary>A child process started by Gerris. Owning it means Gerris is responsible for ending it (G-027).</summary>
public sealed class OwnedProcess : IDisposable
{
    private readonly Process _process;
    private int _captureStarted;

    internal OwnedProcess(Process process, string executable)
    {
        _process = process;
        Executable = executable;
    }

    public int Id => _process.Id;

    public string Executable { get; }

    public StreamWriter StandardInput => _process.StandardInput;

    public StreamReader StandardOutput => _process.StandardOutput;

    public StreamReader StandardError => _process.StandardError;

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    public Task WaitForExitAsync(CancellationToken cancellationToken = default) => _process.WaitForExitAsync(cancellationToken);

    /// <summary>
    /// Drains stdout and stderr concurrently (so a child blocked on a full stderr pipe can never deadlock a stdout
    /// reader) and hands each decoded chunk to <paramref name="sink"/>, one call at a time. Completes when both
    /// streams reach end-of-file. Can be started once.
    /// </summary>
    public Task CaptureOutputAsync(Action<OutputChunk> sink, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sink);
        if (Interlocked.Exchange(ref _captureStarted, 1) != 0)
        {
            throw new InvalidOperationException("Output capture was already started for this process.");
        }

        var gate = new Lock();
        void Deliver(OutputChunk chunk)
        {
            lock (gate)
            {
                sink(chunk);
            }
        }

        return Task.WhenAll(
            PumpAsync(_process.StandardOutput, OutputStream.Stdout, Deliver, cancellationToken),
            PumpAsync(_process.StandardError, OutputStream.Stderr, Deliver, cancellationToken));
    }

    private static async Task PumpAsync(StreamReader reader, OutputStream stream, Action<OutputChunk> deliver, CancellationToken cancellationToken)
    {
        var buffer = new char[8192];
        while (true)
        {
            var read = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            deliver(new OutputChunk(stream, new string(buffer, 0, read)));
        }
    }

    /// <summary>
    /// Kills this process and every descendant it started, then waits for the process to exit. Safe to call
    /// repeatedly and after the process has already exited.
    /// </summary>
    public async Task TerminateTreeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Exited between the check and the kill.
        }

        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _process.Dispose();
}
