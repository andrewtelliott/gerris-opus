namespace Gerris.Debugging;

/// <summary>
/// One lifecycle transition of a managed debug session, as published on <see cref="DebugSessionManager.Events"/>.
/// <see cref="SessionId"/> names the session (see <see cref="ManagedDebugSession.Id"/>); <see cref="State"/> is the state
/// the session entered and <see cref="Trigger"/> is what caused it. Stop details (reason, thread) are read from the session.
/// </summary>
public sealed record DebugEvent(string SessionId, DebugSessionState State, DebugSessionTrigger Trigger);
