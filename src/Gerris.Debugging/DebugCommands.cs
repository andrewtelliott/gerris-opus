using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Results;

namespace Gerris.Debugging;

/// <summary>
/// Run-control commands on the active debug session, in the engine's command registry. The debug toolbar and MCP
/// invoke these same commands. Each fails with <c>invalid_state</c> when no session is active; the session itself
/// decides which requests its current state allows.
/// </summary>
public static class DebugCommands
{
    /// <summary>Continues all threads of the active session.</summary>
    public const string Continue = "gerris.debug.continue";

    /// <summary>Pauses the active session.</summary>
    public const string Pause = "gerris.debug.pause";

    /// <summary>Steps the active session over the current line.</summary>
    public const string StepOver = "gerris.debug.step-over";

    /// <summary>Steps the active session into the next call.</summary>
    public const string StepIn = "gerris.debug.step-in";

    /// <summary>Steps the active session out of the current function.</summary>
    public const string StepOut = "gerris.debug.step-out";

    /// <summary>Restarts the active session.</summary>
    public const string Restart = "gerris.debug.restart";

    /// <summary>Ends the active session.</summary>
    public const string Stop = "gerris.debug.stop";

    /// <summary>
    /// Registers the commands. A command id that is already registered keeps its first registration, as
    /// <see cref="CommandRegistry.Register"/> does.
    /// </summary>
    public static void Register(CommandRegistry commands, DebugSessionManager debugging)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(debugging);

        Add(commands, debugging, Continue, "Continue", (active, ct) => active.Session.ContinueAsync(cancellationToken: ct));
        Add(commands, debugging, Pause, "Pause", (active, ct) => active.Session.PauseAsync(cancellationToken: ct));
        Add(commands, debugging, StepOver, "Step Over", (active, ct) => active.Session.StepOverAsync(cancellationToken: ct));
        Add(commands, debugging, StepIn, "Step Into", (active, ct) => active.Session.StepInAsync(cancellationToken: ct));
        Add(commands, debugging, StepOut, "Step Out", (active, ct) => active.Session.StepOutAsync(cancellationToken: ct));
        Add(commands, debugging, Restart, "Restart Debugging", (active, ct) => debugging.RestartAsync(active.Id, ct));
        Add(commands, debugging, Stop, "Stop Debugging", (active, _) => debugging.TerminateAsync(active.Id));
    }

    private static void Add<T>(
        CommandRegistry commands,
        DebugSessionManager debugging,
        string id,
        string title,
        Func<ManagedDebugSession, CancellationToken, Task<OperationResult<T>>> run) =>
        commands.Register(new CommandDescriptor(id, title, "Debug"), async (_, _, cancellationToken) =>
        {
            var active = debugging.Active;
            if (active is null)
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "No debug session is active.");
            }

            var result = await run(active, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess
                ? OperationResult.Success<JsonElement?>(null)
                : OperationResult<JsonElement?>.Failure(result.Error);
        });
}
