using Avalonia.Threading;
using Gerris.Debugging;

namespace Gerris.Desktop.Debugging;

/// <summary>
/// What the DEBUG panels show: the session, thread and stack frame the user selected. Owned by the UI thread: every
/// method is called there, and the session's state changes are marshalled to it. The frame is cleared when the
/// debuggee resumes or stops again, so a frame from an earlier stop is never shown or used (its
/// <see cref="StackFrameHandle.StopGeneration"/> no longer matches the session).
/// </summary>
internal sealed class DebugSelection
{
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;

    /// <summary>The session the panels show; null when no debug session is active.</summary>
    public DebugSession? Session { get; private set; }

    /// <summary>The thread whose frames are listed; null until one is chosen.</summary>
    public int? ThreadId { get; private set; }

    /// <summary>The frame whose scopes and source are shown; null when none is selected or it became stale.</summary>
    public StackFrameHandle? Frame { get; private set; }

    /// <summary>Raised after any selection change or session state change, on the UI thread.</summary>
    public event Action? Changed;

    /// <summary>Raised after a variable was changed through a panel, on the UI thread, so every panel showing variables re-reads.</summary>
    public event Action? VariablesChanged;

    /// <summary>
    /// Shows <paramref name="session"/> (null for none). Changing the session clears the thread and frame, and the
    /// selection follows its state changes from then on.
    /// </summary>
    public void SetSession(DebugSession? session)
    {
        if (ReferenceEquals(session, Session))
        {
            return;
        }

        if (Session is not null)
        {
            Session.StateChanged -= OnStateChanged;
        }

        Session = session;
        if (session is not null)
        {
            session.StateChanged += OnStateChanged;
        }

        ThreadId = null;
        Frame = null;
        Changed?.Invoke();
    }

    /// <summary>Selects <paramref name="threadId"/> and clears the frame, which belongs to the previous thread.</summary>
    public void SelectThread(int threadId)
    {
        if (ThreadId == threadId && Frame is null)
        {
            return;
        }

        ThreadId = threadId;
        Frame = null;
        Changed?.Invoke();
    }

    /// <summary>Selects <paramref name="frame"/>; a frame from another stop than the session's current one is refused.</summary>
    public bool SelectFrame(StackFrameHandle frame)
    {
        if (Session is null || frame.StopGeneration != Session.StopGeneration)
        {
            return false;
        }

        ThreadId = frame.ThreadId;
        Frame = frame;
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Brings the selection up to date with the session: drops the frame when the session has resumed or stopped again
    /// since it was selected, and tells the panels to re-read.
    /// </summary>
    public void Refresh()
    {
        if (Session is null)
        {
            return;
        }

        if (Frame is { } frame && frame.StopGeneration != Session.StopGeneration)
        {
            Frame = null;
        }

        Changed?.Invoke();
    }

    /// <summary>Tells the panels that a variable's value changed, so each one that shows variables or watches re-reads it.</summary>
    public void NotifyVariablesChanged() => VariablesChanged?.Invoke();

    private void OnStateChanged(DebugSessionStateChange change) => _dispatcher.Post(Refresh);
}
