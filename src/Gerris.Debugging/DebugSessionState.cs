using System.Collections.Frozen;
using Gerris.Debugging.Protocol;

namespace Gerris.Debugging;

/// <summary>Lifecycle of a debug session as a whole.</summary>
public enum DebugSessionState
{
    /// <summary>From creation until the adapter has answered <c>launch</c>/<c>attach</c>.</summary>
    Starting,

    /// <summary>The debuggee is executing.</summary>
    Running,

    /// <summary>At least one thread is known to be suspended, so stack and variable state can be read.</summary>
    Stopped,

    /// <summary>Debugging has ended. Final.</summary>
    Terminated,
}

/// <summary>What moves a session from one state to another.</summary>
public enum DebugSessionTrigger
{
    /// <summary>The adapter answered <c>launch</c>/<c>attach</c> successfully.</summary>
    Started,

    /// <summary>A <c>stopped</c> event.</summary>
    Stopped,

    /// <summary>A <c>continued</c> event, or a successful request that implies execution continues.</summary>
    Resumed,

    /// <summary>A <c>terminated</c> event, a successful <c>disconnect</c>, a failed start or the end of the connection.</summary>
    Terminated,
}

public readonly record struct DebugSessionStateChange(DebugSessionState Previous, DebugSessionState Current, DebugSessionTrigger Trigger);

/// <summary>
/// The session state machine: which transitions exist and which DAP requests are legal in each state. Pure; the
/// session applies it under its lock.
/// <para>
/// Transitions (anything else is illegal and leaves the state unchanged):
/// Starting → Running (Started), Stopped (Stopped), Terminated (Terminated);
/// Running → Stopped (Stopped), Running (Resumed), Terminated (Terminated);
/// Stopped → Running (Resumed), Stopped (Stopped or Started), Terminated (Terminated).
/// A stop can precede the launch response (stop on entry), which is why Started keeps a stopped session stopped.
/// </para>
/// </summary>
public static class DebugSessionStateMachine
{
    /// <summary>Requests that read or drive a suspended thread; DAP object references are only valid while stopped.</summary>
    private static readonly FrozenSet<string> StoppedOnly = new string[]
    {
        "continue", "next", "stepIn", "stepOut", "stepBack", "reverseContinue", "restartFrame", "goto",
        "stackTrace", "scopes", "variables", "setVariable", "setExpression", "stepInTargets", "gotoTargets", "exceptionInfo",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Configuration requests: legal from the adapter's <c>initialized</c> event on, including while starting.
    /// </summary>
    private static readonly FrozenSet<string> Configuration = new string[]
    {
        "setBreakpoints", "setFunctionBreakpoints", DapCommands.SetExceptionBreakpoints, "setDataBreakpoints",
        "setInstructionBreakpoints", "breakpointLocations", "dataBreakpointInfo",
    }.ToFrozenSet(StringComparer.Ordinal);

    public static bool TryTransition(DebugSessionState state, DebugSessionTrigger trigger, out DebugSessionState next)
    {
        DebugSessionState? target = (state, trigger) switch
        {
            (DebugSessionState.Terminated, _) => null,
            (_, DebugSessionTrigger.Terminated) => DebugSessionState.Terminated,
            (_, DebugSessionTrigger.Stopped) => DebugSessionState.Stopped,
            (DebugSessionState.Starting, DebugSessionTrigger.Started) => DebugSessionState.Running,
            (DebugSessionState.Stopped, DebugSessionTrigger.Started) => DebugSessionState.Stopped,
            (DebugSessionState.Running or DebugSessionState.Stopped, DebugSessionTrigger.Resumed) => DebugSessionState.Running,
            _ => null,
        };
        next = target ?? state;
        return target is not null;
    }

    /// <summary>True for the configuration requests, which the adapter accepts from its <c>initialized</c> event on.</summary>
    public static bool IsConfigurationRequest(string command) => Configuration.Contains(command);

    /// <summary>
    /// Whether <paramref name="command"/> may be sent in <paramref name="state"/>. <c>disconnect</c> is always
    /// legal (it also follows a <c>terminated</c> event); nothing else is legal once terminated; <c>pause</c>
    /// needs a running session; the suspended-thread requests need a stopped one; configuration requests and
    /// <c>cancel</c> are legal in every live state; everything else needs a started session.
    /// </summary>
    public static bool Allows(DebugSessionState state, string command)
    {
        if (command == DapCommands.Disconnect)
        {
            return true;
        }

        if (state == DebugSessionState.Terminated)
        {
            return false;
        }

        if (command == "cancel" || Configuration.Contains(command))
        {
            return true;
        }

        if (command == "pause")
        {
            return state == DebugSessionState.Running;
        }

        return StoppedOnly.Contains(command)
            ? state == DebugSessionState.Stopped
            : state is DebugSessionState.Running or DebugSessionState.Stopped;
    }
}
