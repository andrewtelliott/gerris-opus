using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Debugging.Breakpoints;

namespace Gerris.Debugging;

/// <summary>
/// Debug commands in the engine's command registry. The debug toolbar and MCP invoke these same commands.
/// Run-control commands act on the active session and fail with <c>invalid_state</c> when there is none; the
/// session itself decides which requests its current state allows. <see cref="Start"/> takes the configuration
/// name as argument <c>name</c>.
/// </summary>
public static class DebugCommands
{
    /// <summary>Starts a session for the debug configuration named by argument <c>name</c>.</summary>
    public const string Start = "gerris.debug.start";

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
    /// Registers the commands. <paramref name="configurationNamed"/> resolves a configuration name, and
    /// <paramref name="breakpoints"/> is read at each start, so a session started after a workspace opens follows
    /// that workspace's breakpoint store. A command id that is already registered keeps its first registration, as
    /// <see cref="CommandRegistry.Register"/> does.
    /// </summary>
    public static void Register(
        CommandRegistry commands,
        DebugSessionManager debugging,
        Func<string, DebugConfiguration?> configurationNamed,
        Func<BreakpointStore?> breakpoints)
    {
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(debugging);
        ArgumentNullException.ThrowIfNull(configurationNamed);
        ArgumentNullException.ThrowIfNull(breakpoints);

        commands.Register(new CommandDescriptor(Start, "Start Debugging", "Debug", RequiredScopes: ["debug", "execute"]), async (_, arguments, cancellationToken) =>
        {
            if (arguments is not { ValueKind: JsonValueKind.Object } args
                || !args.TryGetProperty("name", out var nameElement)
                || nameElement.ValueKind != JsonValueKind.String)
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidArgument, "Argument 'name' (the debug configuration name) is required.");
            }

            var name = nameElement.GetString()!;
            var configuration = configurationNamed(name);
            if (configuration is null)
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.NotFound, $"No debug configuration named '{name}'.");
            }

            var store = breakpoints();
            var started = store is null
                ? await debugging.StartAsync(configuration, (IReadOnlyList<SourceBreakpoints>?)null, cancellationToken).ConfigureAwait(false)
                : await debugging.StartAsync(configuration, store, cancellationToken).ConfigureAwait(false);
            return AsResult(started);
        });

        Add(commands, debugging, Continue, "Continue", ["debug"], (active, ct) => active.Session.ContinueAsync(cancellationToken: ct));
        Add(commands, debugging, Pause, "Pause", ["debug"], (active, ct) => active.Session.PauseAsync(cancellationToken: ct));
        Add(commands, debugging, StepOver, "Step Over", ["debug"], (active, ct) => active.Session.StepOverAsync(cancellationToken: ct));
        Add(commands, debugging, StepIn, "Step Into", ["debug"], (active, ct) => active.Session.StepInAsync(cancellationToken: ct));
        Add(commands, debugging, StepOut, "Step Out", ["debug"], (active, ct) => active.Session.StepOutAsync(cancellationToken: ct));
        Add(commands, debugging, Restart, "Restart Debugging", ["debug", "execute"], (active, ct) => debugging.RestartAsync(active.Id, ct));
        Add(commands, debugging, Stop, "Stop Debugging", ["debug"], (active, _) => debugging.TerminateAsync(active.Id));
    }

    private static void Add<T>(
        CommandRegistry commands,
        DebugSessionManager debugging,
        string id,
        string title,
        IReadOnlyList<string> scopes,
        Func<ManagedDebugSession, CancellationToken, Task<OperationResult<T>>> run) =>
        commands.Register(new CommandDescriptor(id, title, "Debug", RequiredScopes: scopes), async (_, _, cancellationToken) =>
        {
            var active = debugging.Active;
            if (active is null)
            {
                return OperationResult<JsonElement?>.Failure(ErrorCodes.InvalidState, "No debug session is active.");
            }

            return AsResult(await run(active, cancellationToken).ConfigureAwait(false));
        });

    private static OperationResult<JsonElement?> AsResult<T>(OperationResult<T> result) =>
        result.IsSuccess
            ? OperationResult.Success<JsonElement?>(null)
            : OperationResult<JsonElement?>.Failure(result.Error);
}
