using Gerris.Core.Output;
using Gerris.Platform.Processes;

namespace Gerris.Languages.Lsp;

/// <summary>
/// One running language server, started and ended by <see cref="LanguageServerHost"/>. The JSON-RPC layer talks to
/// it through <see cref="StandardInput"/> and <see cref="StandardOutput"/>; standard error is drained continuously
/// (a server blocked on a full stderr pipe would stall) and its tail is kept for failure reports.
/// </summary>
public sealed class LanguageServerProcess
{
    /// <summary>How long a reported exit waits for the rest of stderr when a surviving descendant holds the pipe open.</summary>
    private static readonly TimeSpan ErrorDrainGrace = TimeSpan.FromSeconds(1);

    private readonly OwnedProcess _process;
    private readonly BoundedOutputBuffer _errors;
    private readonly Task _errorPump;
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal LanguageServerProcess(OwnedProcess process, int maxErrorBytes)
    {
        _process = process;
        _errors = new BoundedOutputBuffer(maxErrorBytes);
        Id = process.Id;
        StandardInput = process.StandardInput.BaseStream;
        StandardOutput = process.StandardOutput.BaseStream;
        var standardError = process.StandardError;
        _errorPump = Task.Run(() => PumpErrorsAsync(standardError));
    }

    public int Id { get; }

    /// <summary>Absolute path of the server executable.</summary>
    public string Executable => _process.Executable;

    /// <summary>The server's standard input: the client writes framed messages here.</summary>
    public Stream StandardInput { get; }

    /// <summary>The server's standard output: the client reads framed messages here. End of stream means the server is gone.</summary>
    public Stream StandardOutput { get; }

    /// <summary>
    /// Completes with the exit code once the process has ended, whether it crashed or Gerris stopped it. The host has
    /// recorded the exit by then, so an acquire that follows sees it.
    /// </summary>
    public Task<int> Exited => _exited.Task;

    public bool HasExited => _exited.Task.IsCompleted;

    /// <summary>The most recent standard error text, capped; a marker replaces whatever was dropped.</summary>
    public string ErrorOutput => _errors.Snapshot().Text;

    /// <summary>Starts watching for the exit. <paramref name="onExited"/> runs once, before <see cref="Exited"/> completes.</summary>
    internal void Watch(Action<int> onExited) => _ = WatchAsync(onExited);

    /// <summary>Kills the server and every descendant, and returns once the exit has been reported.</summary>
    internal async Task TerminateAsync()
    {
        await _process.TerminateTreeAsync().ConfigureAwait(false);
        await _exited.Task.ConfigureAwait(false);
    }

    /// <summary>Closes the process handle and all three pipes. Only for an exited process nobody reads any more.</summary>
    internal void Dispose() => _process.Dispose();

    private async Task WatchAsync(Action<int> onExited)
    {
        await _process.WaitForExitAsync().ConfigureAwait(false);
        await _errorPump.WaitAsync(ErrorDrainGrace).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var exitCode = _process.ExitCode;
        onExited(exitCode);
        _exited.SetResult(exitCode);
    }

    private async Task PumpErrorsAsync(StreamReader standardError)
    {
        var buffer = new char[4096];
        try
        {
            while (true)
            {
                var read = await standardError.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }

                _errors.Append("stderr", new string(buffer, 0, read));
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException or IOException)
        {
            // The pipes were closed under the pump: a descendant outlived the server and still held stderr open.
        }
    }
}
